using System.Security.Claims;

namespace EssentialCSharp.Web.Services;

/// <summary>Builds rate-limit partition keys, so every policy partitions the same way.</summary>
internal static class RateLimitPartitionKeys
{
    /// <summary>
    /// The signed-in user's ID when the request is authenticated, otherwise the client IP address, prefixed with
    /// <paramref name="scope"/> so different policies never share a bucket.
    /// </summary>
    public static string UserOrIp(HttpContext httpContext, string scope) =>
        httpContext.User.Identity?.IsAuthenticated == true
            ? $"{scope}:user:{httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown-user"}"
            : $"{scope}:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown-ip"}";
}
