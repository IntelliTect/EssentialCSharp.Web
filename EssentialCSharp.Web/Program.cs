using System.Security.Claims;
using System.Runtime.InteropServices;
using System.Threading.RateLimiting;
using ModelContextProtocol.Protocol;
using EssentialCSharp.Chat.Common.Extensions;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Areas.Identity.Services.PasswordValidators;
using EssentialCSharp.Web.Auth;
using EssentialCSharp.Web.Controllers;
using EssentialCSharp.Web.Data;
using EssentialCSharp.Web.Extensions;
using EssentialCSharp.Web.Helpers;
using EssentialCSharp.Web.Middleware;
using EssentialCSharp.Web.Services;
using EssentialCSharp.Web.Services.Referrals;
using EssentialCSharp.Web.Tools;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web;

public partial class Program
{
    private static void Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        // Health checks (liveness/readiness probes for ACA and standalone hosting)
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        bool profilerSkippedUnsupportedPlatform = builder.ConfigureApplicationTelemetry();

        // HttpClient defaults — standard retry/circuit breaker for all named clients.
        builder.Services.AddGlobalHttpClientDefaults();

        builder.Services.AddHttpClient("HaveIBeenPwned", c =>
        {
            c.BaseAddress = new Uri("https://api.pwnedpasswords.com/");
            c.DefaultRequestHeaders.UserAgent.ParseAdd("EssentialCSharp.Web/1.0");
            // Short timeout: this check is advisory/fail-open, so cap latency impact on auth flows.
            c.Timeout = TimeSpan.FromSeconds(3);
        });

        builder.Services.AddTrustedForwardedHeaders(builder.Configuration, builder.Environment);
        builder.Services.AddHttpsRedirection(options =>
        {
            options.HttpsPort = 443;
        });

        ConfigurationManager configuration = builder.Configuration;
        string connectionString = builder.Configuration.GetConnectionString("EssentialCSharpWebContextConnection") ?? throw new InvalidOperationException("Connection string 'EssentialCSharpWebContextConnection' not found.");

        builder.Services.AddDbContext<EssentialCSharpWebContext>(options => options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5)));

        if (builder.Environment.IsDevelopment())
        {
            // Must run before DataProtectionHostedService, which reads DataProtectionKeys.
            builder.Services.AddHostedService<DatabaseMigrationService>();
        }

        // Data Protection — persist keys to SQL Server so they survive container restarts.
        // SetApplicationName ensures the discriminator is stable across container hostname changes.
        var dpBuilder = builder.Services.AddDataProtection()
            .SetApplicationName("EssentialCSharpWeb")
            .PersistKeysToDbContext<EssentialCSharpWebContext>();
        var keyVaultKeyUri = builder.Configuration["DataProtection:AzureKeyVaultKeyUri"];
        if (!string.IsNullOrEmpty(keyVaultKeyUri))
        {
            dpBuilder.ProtectKeysWithAzureKeyVault(new Uri(keyVaultKeyUri), new Azure.Identity.DefaultAzureCredential());
        }
        else if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "DataProtection:AzureKeyVaultKeyUri is required in non-Development environments. " +
                "Set the DataProtection__AzureKeyVaultKeyUri environment variable to the Key Vault key URI.");
        }

        builder.Services.AddDefaultIdentity<EssentialCSharpWebUser>(options =>
        {
            // Password settings
            options.User.RequireUniqueEmail = true;
            options.Password.RequiredLength = PasswordRequirementOptions.PasswordMinimumLength;
            options.Password.RequireDigit = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireLowercase = false;
            options.Password.RequiredUniqueChars = 1;

            options.SignIn.RequireConfirmedEmail = true;
            options.SignIn.RequireConfirmedAccount = true;

            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(30);
            options.Lockout.MaxFailedAccessAttempts = 3;

            //TODO: Implement IProtectedUserStore
            //options.Stores.ProtectPersonalData = true;
        })
            .AddEntityFrameworkStores<EssentialCSharpWebContext>()
             .AddUserStore<UniqueEmailUserStore>()
             .AddPasswordValidator<UsernameOrEmailAsPasswordValidator<EssentialCSharpWebUser>>()
             .AddPasswordValidator<Top100000PasswordValidator<EssentialCSharpWebUser>>()
             .AddPasswordValidator<PwnedPasswordValidator<EssentialCSharpWebUser>>();

        builder.Configuration
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .AddUserSecrets<Program>()
            .AddEnvironmentVariables();

        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.HttpOnly = true;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(60);
            options.SlidingExpiration = true;
            // API endpoints must return 401/403 instead of redirecting to the login page.
            // Cookie auth's default behavior (302 redirect) causes fetch() to follow the
            // redirect, eventually hitting the fallback controller and returning a 404.
            options.Events.OnRedirectToLogin = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api")
                    || context.Request.Path.StartsWithSegments("/mcp"))
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else
                    context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api")
                    || context.Request.Path.StartsWithSegments("/mcp"))
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                else
                    context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
        });

        builder.Services.Configure<PasswordHasherOptions>(option =>
        {
            // https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html#pbkdf2
            // Minimum recommended is currently 210,000 iterations for pdkdf2-sha512 as of October 27, 2023
            option.IterationCount = 500000;
        });
        builder.Services.AddScoped<IUserEmailStore<EssentialCSharpWebUser>>(provider =>
        {
            if (!provider.GetRequiredService<UserManager<EssentialCSharpWebUser>>().SupportsUserEmail)
            {
                throw new NotSupportedException("The default UI requires a user store with email support.");
            }
            return (IUserEmailStore<EssentialCSharpWebUser>)provider.GetRequiredService<IUserStore<EssentialCSharpWebUser>>();
        });

        builder.Services.AddScoped<IUserPasswordStore<EssentialCSharpWebUser>>(provider =>
        {
            if (provider.GetRequiredService<IUserStore<EssentialCSharpWebUser>>() is IUserPasswordStore<EssentialCSharpWebUser> userPasswordStore)
            {
                return userPasswordStore;
            }
            throw new NotSupportedException("The default UI requires a user store with password support.");
        });

        builder.Services.AddControllersWithViews(options =>
        {
            options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
        });

        // In Development, a MailPit reference from the Aspire AppHost routes Identity email to that local SMTP
        // catcher; without one, Identity's no-op sender applies. Every other environment uses Mailjet, unchanged.
        IConfigurationSection authMessageSenderSection = builder.Configuration.GetSection(AuthMessageSenderOptions.AuthMessageSender);
        string? mailPitConnectionString = builder.Configuration.GetConnectionString(SmtpEndpoint.ConnectionStringName);
        SmtpEndpoint? smtpEndpoint = null;
        if (builder.Environment.IsDevelopment())
        {
            if (SmtpEndpoint.TryParse(mailPitConnectionString, out smtpEndpoint))
            {
                // Unvalidated: no Mailjet keys are needed locally; only the optional From address is read.
                builder.Services.Configure<AuthMessageSenderOptions>(authMessageSenderSection);
                builder.Services.AddSingleton(smtpEndpoint);
                builder.Services.AddTransient<IEmailSender, SmtpEmailSender>();
            }
        }
        else if (!string.IsNullOrWhiteSpace(mailPitConnectionString))
        {
            // Fail closed: a stray setting must not divert real email to a plaintext local catcher.
            throw new InvalidOperationException(
                $"ConnectionStrings:{SmtpEndpoint.ConnectionStringName} is for local development only and must not be " +
                "set in non-Development environments, which send email through Mailjet.");
        }

        builder.Services.AddMailjetEmailSender(authMessageSenderSection, builder.Environment);
        builder.Services.Configure<SiteSettings>(builder.Configuration.GetSection(SiteSettings.SectionName));
        builder.Services.Configure<ContentRateLimitOptions>(builder.Configuration.GetSection(ContentRateLimitOptions.SectionName));

        // Add services to the container.
        builder.Services.AddRazorPages();
        builder.Services.AddOutputCache();
        builder.Services.AddCaptchaService(builder.Configuration.GetSection(CaptchaOptions.CaptchaSender));
        builder.Services.AddSingleton<ISiteMappingService, SiteMappingService>();
        builder.Services.AddSingleton<ChapterDescriptionService>();
        builder.Services.AddSingleton<IRouteConfigurationService, RouteConfigurationService>();
        builder.Services.AddSingleton<IListingSourceCodeService, ListingSourceCodeService>();
        builder.Services.AddSingleton<IBookToolQueryService, BookToolQueryService>();
        // One instance serves both the query interface and the startup hook that builds the cache.
        builder.Services.AddSingleton<WordCountService>();
        builder.Services.AddSingleton<IWordCountService>(sp => sp.GetRequiredService<WordCountService>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<WordCountService>());
        builder.Services.AddOptions<ReadingOptions>()
            .BindConfiguration(ReadingOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReadingOptions>, ReadingOptionsValidator>();
        builder.Services.AddScoped<IReadingProfileService, ReadingProfileService>();
        builder.Services.AddScoped<IReferralService, ReferralService>();

        // Add AI Chat services using configuration-driven backend selection.
        builder.Services.AddConfiguredChatServices(configuration);

        // MCP server — always enabled, authenticated via opaque DB-backed tokens.
        builder.Services.AddScoped<McpApiTokenService>();

        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton(_ => new ResponseIdValidationService());

        builder.Services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpApiKeyAuthenticationHandler>(
                McpBearerAuthentication.Scheme, _ => { });

        builder.Services.AddAuthorization(options =>
            options.AddPolicy("McpPolicy", policy =>
                policy.AddAuthenticationSchemes(McpBearerAuthentication.Scheme)
                      .RequireAuthenticatedUser()));

        builder.Services.AddCors(options =>
            options.AddPolicy("McpInspectorCors", policy =>
                policy.SetIsOriginAllowed(origin =>
                    Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri)
                    && originUri.IsLoopback
                    && (originUri.Scheme == Uri.UriSchemeHttp || originUri.Scheme == Uri.UriSchemeHttps))
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders("Mcp-Session-Id")));

        builder.Services.AddSingleton<IGuidelinesService, GuidelinesService>();

        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<BookSearchTool>()
            .WithTools<BookListingTool>()
            .WithTools<BookGuidelinesTool>()
            .WithTools<BookContentTool>();

        // Add Rate Limiting for API endpoints
        builder.Services.AddRateLimiter(options =>
        {
            // Global rate limiter for site requests by authenticated user ID or anonymous IP.
            // MCP transport requests use a dedicated named policy attached to MapMcp("/mcp").
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                if (httpContext.Request.Path.StartsWithSegments("/.well-known"))
                    return RateLimitPartition.GetNoLimiter("well-known");

                if (IsMcpTransportRequest(httpContext.Request))
                    return RateLimitPartition.GetNoLimiter("mcp-transport");

                // Reading API endpoints are limited by their own named policies.
                if (httpContext.Request.Path.StartsWithSegments("/api/reading"))
                    return RateLimitPartition.GetNoLimiter("reading-api");

                var partitionKey = httpContext.User.Identity?.IsAuthenticated == true
                    ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown-user"
                    : httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown-ip";

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: partitionKey,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30, // requests per window
                        Window = TimeSpan.FromMinutes(1), // minute window
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0 // No queuing - immediate rejection for better UX
                    });
            });

            options.AddPolicy("ChatEndpoint", httpContext =>
            {
                // Partitioned per-user (when authenticated) or per-IP (anonymous)
                var partitionKey = httpContext.User.Identity?.IsAuthenticated == true
                    ? $"chat-user:{httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown-user"}"
                    : $"chat-ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown-ip"}";

                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: partitionKey,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 15,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    });
            });

            // Reading tracker: per-user limit for the authenticated reading endpoints.
            AddPerUserPerMinutePolicy(options, ReadingController.WriteRateLimitPolicy, "reading-user", permitLimit: 20);
            // Reset has its own per-user bucket so session flushes from open reading tabs cannot make it return 429.
            AddPerUserPerMinutePolicy(options, ReadingController.ResetRateLimitPolicy, "reading-reset", permitLimit: 5);

            // Combined per-minute burst (10/min) + per-hour cap (150/hr) for book content pages.
            // A scraper cycling through the full ~400-page book needs 2+ hours at minimum.
            // See Services/ContentRateLimiterPolicy.cs for implementation.
            options.AddPolicy<string>("content", new ContentRateLimiterPolicy());
            options.AddPolicy<string>(McpRateLimiterPolicy.PolicyName, new McpRateLimiterPolicy());

            // Custom response when rate limit is exceeded
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                int? retryAfterSeconds = RateLimitingResponseHelpers.ApplyRetryAfterHeader(
                    context.HttpContext.Response,
                    context.Lease);
                var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

                if (context.HttpContext.Request.Path.StartsWithSegments("/api/chat"))
                {
                    // Custom rejection handling logic
                    context.HttpContext.Response.ContentType = "application/json";

                    Dictionary<string, object> errorResponse = new()
                    {
                        ["error"] = "Rate limit exceeded. Please wait before sending another message.",
                        ["statusCode"] = 429
                    };
                    if (retryAfterSeconds is int retryAfter)
                        errorResponse["retryAfter"] = retryAfter;

                    await context.HttpContext.Response.WriteAsync(
                        System.Text.Json.JsonSerializer.Serialize(errorResponse),
                        cancellationToken);

                    // Optional logging
                    LogRateLimitExceeded(
                        logger,
                        context.HttpContext.Request.Path,
                        context.HttpContext.User.Identity?.Name ?? "anonymous",
                        context.HttpContext.Connection.RemoteIpAddress);
                    return;
                }

                await context.HttpContext.Response.WriteAsync("Rate limit exceeded. Please try again later.", cancellationToken);

                LogRateLimitExceeded(
                    logger,
                    context.HttpContext.Request.Path,
                    context.HttpContext.User.Identity?.Name ?? "anonymous",
                    context.HttpContext.Connection.RemoteIpAddress);
            };
        });

        if (!builder.Environment.IsDevelopment())
        {
            builder.Services.AddAuthentication()
             .AddMicrosoftAccount(microsoftoptions =>
             {
                 microsoftoptions.ClientId = configuration["authentication:microsoft:clientid"] ?? throw new InvalidOperationException("authentication:microsoft:clientid unexpectedly null");
                 microsoftoptions.ClientSecret = configuration["authentication:microsoft:clientsecret"] ?? throw new InvalidOperationException("authentication:microsoft:clientsecret unexpectedly null");
             })
             .AddGitHub(o =>
             {
                 o.ClientId = configuration["authentication:github:clientId"] ?? throw new InvalidOperationException("github:clientId unexpectedly null");
                 o.ClientSecret = configuration["authentication:github:clientSecret"] ?? throw new InvalidOperationException("github:clientSecret unexpectedly null");

                 // Grants access to read a user's profile data.
                 // https://docs.github.com/en/developers/apps/building-oauth-apps/scopes-for-oauth-apps
                 o.Scope.Add("read:user");
             });
        }

        WebApplication app = builder.Build();

        if (smtpEndpoint is not null)
        {
            // MailKit's SMTP span source always exists; its meters (experimental) must be created explicitly.
            // Attributes are server, port, peer IP, operation and error type only; no addresses or content.
            // Parameterless on purpose: MailKit caches the meter in a static (??=), so a meter from this host's
            // IMeterFactory would be disposed with the host and reused by any later host in the same process.
            MailKit.Telemetry.SmtpClient.Configure();
            MailKit.Telemetry.Socket.Configure();
        }

        if (profilerSkippedUnsupportedPlatform)
            LogSkippingUnsupportedAzureMonitorProfiler(
                app.Services.GetRequiredService<ILogger<Program>>(),
                RuntimeInformation.OSDescription);

        // Configure the HTTP request pipeline.
        if (!app.Environment.IsDevelopment())
        {
            SiteSettings siteSettings = app.Services.GetRequiredService<IOptions<SiteSettings>>().Value;
            if (!Uri.TryCreate(siteSettings.BaseUrl, UriKind.Absolute, out Uri? configuredBaseUri))
            {
                throw new InvalidOperationException($"Invalid {SiteSettings.SectionName}:{nameof(SiteSettings.BaseUrl)} value: '{siteSettings.BaseUrl}'.");
            }
            string apexHost = configuredBaseUri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? configuredBaseUri.Host[4..]
                : configuredBaseUri.Host;
            string wwwHost = $"www.{apexHost}";
            Uri apexUri = new UriBuilder(configuredBaseUri) { Host = apexHost }.Uri;
            string redirectScheme = apexUri.Scheme;
            HostString redirectHost = new HostString(apexUri.Authority);

            app.UseExceptionHandler(exceptionApp =>
            {
                exceptionApp.Run(async context =>
                {
                    var exceptionFeature = context.Features.Get<IExceptionHandlerFeature>();
                    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
                    LogUnhandledException(logger, exceptionFeature?.Error, context.Request.Path);

                    if (context.Request.Path.StartsWithSegments("/mcp"))
                    {
                        await McpJsonRpcResponseWriter.WriteErrorAsync(
                            context.Response,
                            StatusCodes.Status500InternalServerError,
                            -32603,
                            "An unexpected error occurred while processing the MCP request.",
                            context.RequestAborted);
                    }
                    else if (context.Request.Path.StartsWithSegments("/api"))
                    {
                        context.Response.StatusCode = 500;
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsJsonAsync(new { error = "An unexpected error occurred" });
                    }
                    else
                    {
                        context.Response.Redirect("/Home/Error?statusCode=500");
                    }
                });
            });
            // Skip manual UseForwardedHeaders when ASPNETCORE_FORWARDEDHEADERS_ENABLED=true;
            // the built-in startup filter already called it before this pipeline runs.
            if (!string.Equals(app.Configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
            {
                app.UseForwardedHeaders();
            }

            string csp = BuildContentSecurityPolicy(app.Configuration, app.Logger);

            SecurityHeadersBuilder securityHeaders = new SecurityHeadersBuilder()
                .AddDefaultSecurePolicy()
                .AddContentSecurityPolicy(csp);
            if (!app.Environment.IsProduction())
            {
                // Keeps non-production deployments (e.g. dev.essentialcsharp.com) out of search results.
                securityHeaders.AddCustomHeader("X-Robots-Tag", "noindex, nofollow");
            }
            app.UseSecurityHeadersMiddleware(securityHeaders);

            // Redirect configured www host to configured apex host (permanent 301).
            // Must be after UseForwardedHeaders so the Host header reflects the real hostname.
            app.Use(async (context, next) =>
            {
                if (string.Equals(context.Request.Host.Host, wwwHost, StringComparison.OrdinalIgnoreCase))
                {
                    string redirectUrl = UriHelper.BuildAbsolute(redirectScheme, redirectHost, context.Request.PathBase, context.Request.Path, context.Request.QueryString);
                    context.Response.Redirect(redirectUrl, permanent: true);
                    return;
                }
                await next(context);
            });
        }
        else
        {
            app.UseDeveloperExceptionPage();
            if (!string.Equals(app.Configuration["ASPNETCORE_FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
            {
                app.UseForwardedHeaders();
            }

            // Report-only in Development: a host the policy would block shows up as a console
            // violation locally, without breaking dev tooling.
            app.UseSecurityHeadersMiddleware(new SecurityHeadersBuilder()
                .AddContentSecurityPolicyReportOnly(BuildContentSecurityPolicy(app.Configuration, app.Logger)));
        }

        app.MapHealthChecks("/health").DisableRateLimiting();
        app.MapHealthChecks("/alive", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        }).DisableRateLimiting();

        // Build identity for deployment checks.
        app.MapMethods("/version", [HttpMethods.Get, HttpMethods.Head], (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(BuildInfo.Current);
        }).DisableRateLimiting();

        if (!app.Environment.IsDevelopment())
        {
            app.UseHttpsRedirection();
        }
        app.UseStaticFiles();

        app.UseRouting();

        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/mcp"),
            branch => branch.UseCors("McpInspectorCors"));

        app.UseAuthentication();

        // /mcp uses a named non-default scheme. Normalize the principal before
        // rate limiting so valid MCP requests partition by MCP user while
        // missing/invalid bearer requests fall back to the anonymous/IP bucket
        // instead of inheriting the site's cookie principal.
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/mcp"),
            branch => branch.UseMiddleware<McpTokenNormalizationMiddleware>());

        app.UseRateLimiter();

        app.UseAuthorization();
        app.UseOutputCache();

        app.UseMiddleware<ReferralMiddleware>();

        app.MapRazorPages();
        app.MapDefaultControllerRoute();

        app.MapMethods("/mcp", [HttpMethods.Get], (HttpResponse response) =>
        {
            response.Headers.Append("Allow", HttpMethods.Post);
            response.Headers.CacheControl = "no-store";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        });

        app.MapMcp("/mcp")
            .RequireAuthorization("McpPolicy")
            .RequireRateLimiting(McpRateLimiterPolicy.PolicyName);

        app.Map("/.well-known", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }).DisableRateLimiting();

        app.Map("/.well-known/{**path}", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }).DisableRateLimiting();

        app.MapFallbackToController("Index", "Home");

        // Construct content-backed singletons now so an unreadable content file fails startup (the new
        // revision never takes traffic) instead of surfacing as a 500 on the first page request.
        app.Services.GetRequiredService<ChapterDescriptionService>();
        app.Services.GetRequiredService<IGuidelinesService>();

        // Validate sitemap data at startup — logs errors but allows startup to continue
        var siteMappingService = app.Services.GetRequiredService<ISiteMappingService>();
        var logger = app.Services.GetRequiredService<ILogger<Program>>();

        try
        {
            SitemapXmlHelpers.EnsureSitemapHealthy(siteMappingService.SiteMappings.ToList());
            LogSitemapValidationSucceeded(logger);
        }
        catch (InvalidOperationException ex)
        {
            LogSitemapValidationFailed(logger, ex);
            // Continue startup even if sitemap validation fails
        }

        app.Run();
    }

    private static bool IsMcpTransportRequest(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Path == "/mcp";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit exceeded on {Path}. User: {User}, IP: {IpAddress}")]
    private static partial void LogRateLimitExceeded(ILogger<Program> logger, PathString path, string user, System.Net.IPAddress? ipAddress);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception on {Path}")]
    private static partial void LogUnhandledException(ILogger<Program> logger, Exception? exception, PathString path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sitemap validation completed successfully during application startup")]
    private static partial void LogSitemapValidationSucceeded(ILogger<Program> logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to validate sitemap during application startup")]
    private static partial void LogSitemapValidationFailed(ILogger<Program> logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignoring invalid TryDotNet origin in CSP: {Origin}")]
    private static partial void LogIgnoringInvalidTryDotNetOrigin(ILogger logger, string origin);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Azure Monitor profiler is not supported on this platform ({Platform}). Skipping profiler registration and continuing with Azure Monitor telemetry export.")]
    private static partial void LogSkippingUnsupportedAzureMonitorProfiler(ILogger<Program> logger, string platform);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Application Insights connection string has a non-HTTPS or unparseable IngestionEndpoint value ({Endpoint}); omitting from CSP connect-src.")]
    private static partial void LogInvalidApplicationInsightsIngestionEndpoint(ILogger logger, string? endpoint);

    /// <summary>
    /// Adds a fixed-window policy with its own bucket per signed-in user (per IP if there is no user id), without queuing.
    /// </summary>
    private static void AddPerUserPerMinutePolicy(RateLimiterOptions options, string policyName, string partitionPrefix, int permitLimit) =>
        options.AddPolicy(policyName, httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"{partitionPrefix}:{httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitLimit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));

    internal static string BuildContentSecurityPolicy(IConfiguration configuration, ILogger? logger = null)
    {
        string[] hCaptcha = ["https://hcaptcha.com", "https://*.hcaptcha.com"];
        // Clarity's tag (www.clarity.ms) loads its tracker from scripts.clarity.ms and load-balances
        // across [a-z].clarity.ms, so allow the wildcard plus c.bing.com as Clarity's CSP docs require:
        // https://learn.microsoft.com/clarity/setup-and-installation/clarity-csp
        string[] clarity = ["https://*.clarity.ms", "https://c.bing.com"];
        string[] tryDotNet = GetTryDotNetCspSources(configuration["TryDotNet:Origin"], logger);
        string[] applicationInsights = GetApplicationInsightsCspSources(configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"], logger);

        (string Directive, string[] Sources)[] policy =
        [
            ("default-src", ["'self'"]),
            // jsDelivr is only used for DocSearch (wwwroot/js/algoliaDocSearch.js), so allow just that package path.
            ("script-src", ["'self'", "'unsafe-inline'", "https://cdn.jsdelivr.net/npm/@docsearch/", .. clarity, "www.googletagmanager.com", "js.monitor.azure.com", .. hCaptcha, .. tryDotNet]),
            ("style-src", ["'self'", $"'nonce-{CspNonce.Placeholder}'", "cdnjs.cloudflare.com", "fonts.googleapis.com", .. hCaptcha]),
            ("style-src-attr", ["'unsafe-inline'"]),
            ("font-src", ["'self'", "fonts.gstatic.com", "cdnjs.cloudflare.com"]),
            ("img-src", ["'self'", "data:", "https:"]),
            // Application Insights fetches its CDN config from js.monitor.azure.com.
            ("connect-src", ["'self'", .. hCaptcha, "https://api.pwnedpasswords.com", "https://*.algolia.net", "https://*.algolianet.com",
                "https://*.google-analytics.com", .. clarity, "https://js.monitor.azure.com", "https://*.in.applicationinsights.azure.com",
                .. applicationInsights, .. tryDotNet]),
            ("frame-src", [.. hCaptcha, .. tryDotNet]),
            ("worker-src", ["blob:"]),
            ("frame-ancestors", ["'none'"]),
            ("base-uri", ["'self'"]),
            ("form-action", ["'self'", "https://login.microsoftonline.com", "https://github.com"]),
        ];

        return string.Join("; ", policy.Select(entry => $"{entry.Directive} {string.Join(' ', entry.Sources)}"));
    }

    private static string[] GetTryDotNetCspSources(string? origin, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return [];
        }

        if (Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
        {
            return [uri.GetLeftPart(UriPartial.Authority)];
        }

        if (logger is not null)
        {
            LogIgnoringInvalidTryDotNetOrigin(logger, origin);
        }
        return [];
    }

    private static string[] GetApplicationInsightsCspSources(string? connectionString, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return [];
        }

        string? ingestionEndpoint = GetConnectionStringValue(connectionString, "IngestionEndpoint");
        if (string.IsNullOrWhiteSpace(ingestionEndpoint)
            || !Uri.TryCreate(ingestionEndpoint, UriKind.Absolute, out Uri? ingestionUri)
            || ingestionUri.Scheme != Uri.UriSchemeHttps)
        {
            if (logger is not null)
            {
                LogInvalidApplicationInsightsIngestionEndpoint(logger, ingestionEndpoint);
            }
            return [];
        }

        return [ingestionUri.GetLeftPart(UriPartial.Authority)];
    }

    private static string? GetConnectionStringValue(string connectionString, string key)
    {
        foreach (string segment in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separatorIndex = segment.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            string currentKey = segment[..separatorIndex];
            if (!currentKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return segment[(separatorIndex + 1)..].Trim('"');
        }

        return null;
    }
}
