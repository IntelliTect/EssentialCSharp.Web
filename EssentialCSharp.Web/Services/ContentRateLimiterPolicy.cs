using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Services;

/// <summary>
/// Rate limiting policy for book content pages (HomeController.Index): a per-minute limit chained with a per-hour
/// limit (see the constants below). Authenticated users get higher limits, partitioned by user ID; anonymous users
/// are partitioned by IP. Requests carrying the configured link checker key are not limited.
/// </summary>
internal sealed class ContentRateLimiterPolicy : IRateLimiterPolicy<string>
{
    private const int AnonymousPerMinute = 10;
    private const int AnonymousPerHour = 20;
    private const int AuthenticatedPerMinute = 20;
    private const int AuthenticatedPerHour = 60;

    internal const string LinkCheckerKeyHeader = "X-LinkChecker-Key";

    // Null defers to the global OnRejected handler registered in Program.cs
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => null;

    public RateLimitPartition<string> GetPartition(HttpContext httpContext)
    {
        if (HasValidLinkCheckerKey(httpContext))
        {
            return RateLimitPartition.GetNoLimiter("link-checker");
        }

        bool isAuthenticated = httpContext.User.Identity?.IsAuthenticated == true;

        // Use stable user ID (GUID) for authenticated users so the bucket survives
        // username changes and doesn't conflate login/logout with scraping.
        string partitionKey = RateLimitPartitionKeys.UserOrIp(httpContext, "content");

        int perMinuteLimit = isAuthenticated ? AuthenticatedPerMinute : AnonymousPerMinute;
        int perHourLimit = isAuthenticated ? AuthenticatedPerHour : AnonymousPerHour;

        return RateLimitPartition.Get(partitionKey, _ => new OwnedChainedRateLimiter(
            new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
            {
                PermitLimit = perMinuteLimit,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 3,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            }),
            new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = perHourLimit,
                Window = TimeSpan.FromHours(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            })
        ));
    }

    private static bool HasValidLinkCheckerKey(HttpContext httpContext)
    {
        string? expectedKey = httpContext.RequestServices
            .GetService<IOptions<ContentRateLimitOptions>>()?.Value.LinkCheckerKey;
        if (string.IsNullOrEmpty(expectedKey))
        {
            return false;
        }

        string? providedKey = httpContext.Request.Headers[LinkCheckerKeyHeader];
        if (string.IsNullOrEmpty(providedKey))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(providedKey),
            Encoding.UTF8.GetBytes(expectedKey));
    }
}
