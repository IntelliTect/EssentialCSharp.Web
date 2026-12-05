using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>
/// Remembers, in a protected cookie, which account this browser just registered. The first email confirmation
/// keeps the password chosen at registration only when the link is opened in that same browser; anywhere else,
/// the person clicking proved only that they own the mailbox, so they are asked to choose their own password.
/// </summary>
/// <remarks>
/// The user binding comes from the protector's purpose: the cookie protects a constant marker under a sub-purpose of
/// the account's ID, so it unprotects only when checked against that same account.
/// </remarks>
public sealed class RegistrationBrowserBinding(
    IDataProtectionProvider dataProtectionProvider,
    IOptions<DataProtectionTokenProviderOptions> tokenOptions)
{
    internal const string CookieName = ".EssentialCSharp.RegistrationBinding";
    private const string CookiePath = "/Identity/Account";
    private const string Purpose = "EssentialCSharp.Web.RegistrationBrowserBinding.v1";
    private const string Marker = "registered-in-this-browser";

    // Confirmation links are emailed with the default token provider, so the binding lasts as long as the link.
    private TimeSpan Lifetime => tokenOptions.Value.TokenLifespan;

    private ITimeLimitedDataProtector ProtectorFor(string userId) =>
        dataProtectionProvider.CreateProtector(Purpose, userId).ToTimeLimitedDataProtector();

    public void Issue(HttpContext httpContext, string userId)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentException.ThrowIfNullOrEmpty(userId);

        string value = ProtectorFor(userId).Protect(Marker, Lifetime);
        httpContext.Response.Cookies.Append(CookieName, value, CreateCookieOptions(httpContext, DateTimeOffset.UtcNow.Add(Lifetime)));
    }

    public bool IsBoundTo(HttpContext httpContext, string userId)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (string.IsNullOrEmpty(userId)
            || !httpContext.Request.Cookies.TryGetValue(CookieName, out string? value)
            || string.IsNullOrEmpty(value))
        {
            return false;
        }

        try
        {
            return string.Equals(ProtectorFor(userId).Unprotect(value), Marker, StringComparison.Ordinal);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Issued for another account, expired, tampered with or protected with a key that no longer exists.
            return false;
        }
    }

    public void Clear(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (httpContext.Request.Cookies.ContainsKey(CookieName))
        {
            httpContext.Response.Cookies.Delete(CookieName, CreateCookieOptions(httpContext, expires: null));
        }
    }

    private static CookieOptions CreateCookieOptions(HttpContext httpContext, DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = httpContext.Request.IsHttps,
        // Lax so the cookie is sent when the user follows the emailed link (a top-level GET navigation).
        SameSite = SameSiteMode.Lax,
        Path = CookiePath,
        IsEssential = true,
        Expires = expires,
    };
}
