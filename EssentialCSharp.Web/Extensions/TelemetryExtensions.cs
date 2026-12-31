using System.Diagnostics;
using System.Security.Claims;
using Azure.Monitor.OpenTelemetry.Profiler;
using EssentialCSharp.Web.Services;
using Microsoft.OpenTelemetry;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace EssentialCSharp.Web.Extensions;

internal static class TelemetryExtensions
{
    /// <returns>True when the selected Azure profiler is unsupported on this OS.</returns>
    internal static bool ConfigureApplicationTelemetry(this IHostApplicationBuilder builder)
    {
        string? connectionString = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        ExportTarget exporters = TelemetryExporterSelector.Select(
            connectionString,
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
            builder.Environment.IsDevelopment());
        bool useAzureMonitor = exporters.HasFlag(ExportTarget.AzureMonitor);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
        {
            // Filter runs before the response exists, so it cannot keep failed health probes.
            // Probe paths are decided in EnrichWithHttpResponse instead.
            options.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/version");
            // Response enrichment runs after authentication has populated HttpContext.User.
            options.EnrichWithHttpResponse = (activity, response) =>
            {
                if (IsSuccessfulHealthProbe(response))
                {
                    DropActivity(activity);
                    return;
                }

                var user = response.HttpContext.User;
                if (user.Identity?.IsAuthenticated == true
                    && user.FindFirstValue(ClaimTypes.NameIdentifier) is string userId
                    && !string.IsNullOrWhiteSpace(userId))
                {
                    activity.SetTag("enduser.id", userId);
                }
            };
        });

        var otel = builder.Services.AddOpenTelemetry()
            // MailKit meters only emit after Telemetry.*.Configure (Development MailPit SMTP sender only; see Program).
            .WithMetrics(metrics => metrics.AddRuntimeInstrumentation()
                .AddMeter(MailKit.Telemetry.SmtpClient.MeterName, MailKit.Telemetry.Socket.MeterName))
            .WithTracing(tracing => tracing.AddSource(builder.Environment.ApplicationName)
                .AddSource(MailKit.Telemetry.SmtpClient.ActivitySourceName));

        if (useAzureMonitor)
        {
            otel.UseMicrosoftOpenTelemetry(options =>
            {
                options.Exporters = exporters;
                options.AzureMonitor.ConnectionString = connectionString;
                // Avoid enabling additional AI/agent telemetry during migration.
                options.Instrumentation.EnableOpenAIInstrumentation = false;
                options.Instrumentation.EnableSemanticKernelInstrumentation = false;
                options.Instrumentation.EnableAgentFrameworkInstrumentation = false;
                options.Instrumentation.EnableAgent365Instrumentation = false;
            });

            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                otel.AddAzureMonitorProfiler();
                return false;
            }

            return true;
        }

        // The distro starts Azure SDK statistics even in OTLP-only mode; keep local Aspire on the standard SDK.
        otel.WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
            .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddSqlClientInstrumentation());
        if (exporters.HasFlag(ExportTarget.Otlp))
        {
            otel.UseOtlpExporter();
        }

        return false;
    }

    /// <summary>
    /// Container Apps probes hit /health and /alive every 10s per replica. Successful probes are noise;
    /// failed ones (5xx, e.g. 503 Unhealthy) must reach Application Insights so the health alert can fire.
    /// </summary>
    internal static bool IsSuccessfulHealthProbe(HttpResponse response)
    {
        PathString path = response.HttpContext.Request.Path;
        return (path.StartsWithSegments("/health") || path.StartsWithSegments("/alive"))
            && response.StatusCode < StatusCodes.Status500InternalServerError;
    }

    /// <summary>
    /// Does what the instrumentation's own Filter does, but at the end of the request.
    /// EnrichWithHttpResponse runs before Activity.Stop, and the OpenTelemetry SDK skips every
    /// processor for an activity whose IsAllDataRequested is false when it stops. That covers the
    /// Azure Monitor trace exporter and also its standard-metrics and Live Metrics processors,
    /// which ignore the Recorded flag, so clearing Recorded in a processor's OnEnd would not be enough.
    /// </summary>
    private static void DropActivity(Activity activity)
    {
        activity.IsAllDataRequested = false;
        activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
    }
}
