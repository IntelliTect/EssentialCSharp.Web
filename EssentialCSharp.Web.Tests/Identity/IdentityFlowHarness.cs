using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Tests.Identity;

/// <summary>
/// Drives the Identity pages over HTTP the way separate people in separate browsers would, with email captured
/// instead of sent. Used by the account-takeover regression tests. Dispose it to shut its test host down.
/// </summary>
internal sealed class IdentityFlowHarness : IAsyncDisposable
{
    public const string ApplicationCookieName = ".AspNetCore.Identity.Application";

    // Not in the bundled top-100,000 list, and the shared test factory stubs out the Have I Been Pwned lookup.
    public const string StrongPassword = "Quiet-Harbor-Lantern-4821";
    public const string OtherStrongPassword = "Copper-Meadow-Violin-7305";

    private readonly WebApplicationFactory<Program> _factory;

    // Each browser's HTTP client and cookie handler, disposed with the harness.
    private readonly List<IDisposable> _browserResources = [];

    public IdentityFlowHarness(
        WebApplicationFactory<Program> baseFactory,
        string? hostHeader = null,
        Action<IServiceCollection>? configureServices = null)
    {
        _factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Email);
            configureServices?.Invoke(services);
        }));
        HostHeader = hostHeader;
    }

    public RecordingEmailSender Email { get; } = new();

    public IServiceProvider Services => _factory.Services;

    private string? HostHeader { get; }

    public static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid():N}@example.test";

    public Browser NewBrowser()
    {
        CookieContainer cookies = new();
        CookieContainerHandler cookieHandler = new(cookies);
        _browserResources.Add(cookieHandler);
        HttpClient client = _factory.CreateDefaultClient(cookieHandler);
        _browserResources.Add(client);
        return new Browser(client, cookies, HostHeader);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IDisposable resource in _browserResources)
        {
            resource.Dispose();
        }
        await _factory.DisposeAsync();
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        using IServiceScope scope = Services.CreateScope();
        return await action(scope.ServiceProvider);
    }

    public Task<EssentialCSharpWebUser?> FindUserAsync(string email) =>
        InScopeAsync(sp => sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>().FindByEmailAsync(email));

    public Task<IList<UserLoginInfo>> GetLoginsAsync(string email) => InScopeAsync(async sp =>
    {
        UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
        EssentialCSharpWebUser user = await users.FindByEmailAsync(email) ?? throw new InvalidOperationException($"No user {email}.");
        return await users.GetLoginsAsync(user);
    });

    /// <summary>Creates a confirmed account directly, optionally with a password.</summary>
    public Task<string> CreateConfirmedUserAsync(string email, string? password) => InScopeAsync(async sp =>
    {
        UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
        EssentialCSharpWebUser user = new() { UserName = email, Email = email, EmailConfirmed = true };
        IdentityResult result = password is null ? await users.CreateAsync(user) : await users.CreateAsync(user, password);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
        }
        return user.Id;
    });

    /// <summary>
    /// Builds the cookie the external-login middleware sets after a successful GitHub/Microsoft sign-in, standing in
    /// for a real OAuth round trip.
    /// </summary>
    /// <param name="linkingUserId">
    /// When set, the cookie is the one left by "link an external login" from Manage for this signed-in user.
    /// </param>
    public (string Name, string Value) CreateExternalLoginCookie(string provider, string providerKey, string? linkingUserId = null)
    {
        using IServiceScope scope = Services.CreateScope();
        CookieAuthenticationOptions options = scope.ServiceProvider
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ExternalScheme);
        ClaimsIdentity identity = new(
            [new Claim(ClaimTypes.NameIdentifier, providerKey), new Claim(ClaimTypes.Name, providerKey)],
            provider);
        AuthenticationProperties properties = new()
        {
            IssuedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        properties.Items["LoginProvider"] = provider;
        if (linkingUserId is not null)
        {
            properties.Items["XsrfId"] = linkingUserId;
        }
        AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), properties, IdentityConstants.ExternalScheme);
        return (options.Cookie.Name!, options.TicketDataFormat.Protect(ticket));
    }

    /// <summary>Returns the link in the last email with this subject sent to this address.</summary>
    public string LinkFromEmail(string to, string subject)
    {
        string body = Email.Last(to, subject).Body;
        Match match = Regex.Match(body, "href='([^']+)'");
        if (!match.Success)
        {
            throw new InvalidOperationException($"No link in '{subject}' email to {to}.");
        }
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    public static string PathAndQuery(string absoluteLink) => new Uri(absoluteLink).PathAndQuery;

    /// <summary>Extracts and decodes the <c>code</c> query value of an emailed link.</summary>
    public static string DecodeCode(string link)
    {
        string code = Regex.Match(link, "[?&]code=([^&]+)").Groups[1].Value;
        return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(WebUtility.UrlDecode(code)));
    }

    /// <summary>Opens the last confirmation link sent to <paramref name="email"/> and presses "Confirm my email".</summary>
    public Task<HttpResponseMessage> ConfirmEmailAsync(Browser browser, string email)
    {
        string link = PathAndQuery(LinkFromEmail(email, "Confirm your email"));
        return browser.PostFormAsync(link, []);
    }

    /// <summary>Resets the password through the ForgotPassword and ResetPassword pages.</summary>
    public async Task ResetPasswordThroughPagesAsync(Browser browser, string email, string newPassword)
    {
        using HttpResponseMessage forgot = await browser.PostFormAsync("/Identity/Account/ForgotPassword", new() { ["Input.Email"] = email });
        string resetLink = LinkFromEmail(email, "Reset Password");
        using HttpResponseMessage reset = await browser.PostFormAsync(
            "/Identity/Account/ResetPassword",
            new()
            {
                ["Input.Email"] = email,
                ["Input.Password"] = newPassword,
                ["Input.ConfirmPassword"] = newPassword,
                ["Input.Code"] = DecodeCode(resetLink),
            },
            getUrl: PathAndQuery(resetLink));
        if (reset.Headers.Location?.OriginalString.Contains("ResetPasswordConfirmation", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException($"Password reset failed: {(int)reset.StatusCode} {reset.Headers.Location}");
        }
    }

    internal sealed class RecordingEmailSender : IEmailSender
    {
        private readonly List<(string To, string Subject, string Body)> _Sent = [];

        public IReadOnlyList<(string To, string Subject, string Body)> Sent
        {
            get { lock (_Sent) { return [.. _Sent]; } }
        }

        public Task SendEmailAsync(string email, string subject, string htmlMessage)
        {
            lock (_Sent) { _Sent.Add((email, subject, htmlMessage)); }
            return Task.CompletedTask;
        }

        public (string To, string Subject, string Body) Last(string to, string subject) =>
            Sent.Last(m => m.To == to && m.Subject == subject);

        public int CountTo(string to) => Sent.Count(m => m.To == to);
    }
}

/// <summary>One person's browser: keeps its own cookies and fills in antiforgery and captcha fields.</summary>
internal sealed class Browser(HttpClient client, CookieContainer cookies, string? hostHeader)
{
    private static readonly Uri _SiteRoot = new("http://localhost/");

    public bool HasCookie(string name) => cookies.GetCookies(_SiteRoot).Any(c => c.Name == name && !c.Expired);

    public string? GetCookie(string name) => cookies.GetCookies(_SiteRoot).FirstOrDefault(c => c.Name == name && !c.Expired)?.Value;

    public void SetCookie((string Name, string Value) cookie) => cookies.Add(_SiteRoot, new Cookie(cookie.Name, cookie.Value, "/"));

    public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(HttpMethod.Get, url);

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Dictionary<string, string>? form = null)
    {
        using HttpRequestMessage request = new(method, url);
        if (hostHeader is not null)
        {
            request.Headers.Host = hostHeader;
        }
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }
        return await client.SendAsync(request);
    }

    /// <summary>GETs the form page for its antiforgery token, then POSTs the form with a passing captcha response.</summary>
    public async Task<HttpResponseMessage> PostFormAsync(
        string url,
        Dictionary<string, string> form,
        string? getUrl = null,
        string captchaResponse = "test-captcha-response")
    {
        using HttpResponseMessage page = await GetAsync(getUrl ?? url);
        string html = await page.Content.ReadAsStringAsync();
        Match token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        if (!token.Success)
        {
            throw new InvalidOperationException($"No antiforgery token on {getUrl ?? url} ({(int)page.StatusCode}).");
        }

        Dictionary<string, string> fields = new(form)
        {
            ["__RequestVerificationToken"] = token.Groups[1].Value,
            [CaptchaOptions.HttpPostResponseKeyName] = captchaResponse,
        };
        return await SendAsync(HttpMethod.Post, url, fields);
    }

    public async Task<bool> LogInWithPasswordAsync(string email, string password)
    {
        using HttpResponseMessage response = await PostFormAsync(
            "/Identity/Account/Login",
            new() { ["Input.Email"] = email, ["Input.Password"] = password });
        return HasCookie(IdentityFlowHarness.ApplicationCookieName);
    }
}
