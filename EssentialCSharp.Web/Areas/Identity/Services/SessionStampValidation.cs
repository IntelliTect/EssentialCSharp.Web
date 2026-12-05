using EssentialCSharp.Web.Areas.Identity.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>
/// Checks the sign-in cookie's security stamp on every authenticated request, then runs the standard validator
/// (which refreshes the cookie's claims once per <see cref="SecurityStampValidatorOptions.ValidationInterval"/>).
/// </summary>
/// <remarks>
/// A password reset rotates the stamp, but the standard validator re-checks a cookie only once per interval. Inside
/// that window a session the owner had just ended could still act: post a form whose page re-issues the cookie with
/// the current stamp, or open a GET handler that writes (linking an external login, generating an authenticator
/// key). Checking the stamp before any page code runs ends the session immediately, whatever the method; a person
/// changing their own credentials in this request passes the check and still gets their cookie re-issued.
/// The cost is one user lookup per authenticated request. Unlike a zero interval, the cookie isn't rewritten on every
/// response.
/// </remarks>
public static class SessionStampValidation
{
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Principal is not null)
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
}
