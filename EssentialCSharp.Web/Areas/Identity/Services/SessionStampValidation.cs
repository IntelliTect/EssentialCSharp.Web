using EssentialCSharp.Web.Areas.Identity.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>
/// Validates the sign-in cookie's security stamp on every request that can change something, and on the usual
/// <see cref="SecurityStampValidatorOptions.ValidationInterval"/> otherwise.
/// </summary>
/// <remarks>
/// A password reset rotates the stamp, but the standard validator re-checks a cookie only once per interval. Inside
/// that window a session the owner had just ended could post a form whose page re-issues the cookie with the
/// <em>current</em> stamp (profile, password and login changes all do), and so keep the session for good. Checking
/// before any state-changing request runs closes that, while a person changing their own password or logins in this
/// request still gets their cookie re-issued. Reads stay on the interval, so ordinary page views cost no extra query.
/// </remarks>
public static class SessionStampValidation
{
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Principal is not null && !IsSafeMethod(context.HttpContext.Request.Method))
        {
            SignInManager<EssentialCSharpWebUser> signInManager =
                context.HttpContext.RequestServices.GetRequiredService<SignInManager<EssentialCSharpWebUser>>();
            if (await signInManager.ValidateSecurityStampAsync(context.Principal) is null)
            {
                // The same response the standard validator gives a stale cookie.
                context.RejectPrincipal();
                await signInManager.SignOutAsync();
                return;
            }
        }

        await SecurityStampValidator.ValidatePrincipalAsync(context);
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);
}
