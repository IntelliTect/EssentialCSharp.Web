using EssentialCSharp.Web.Areas.Identity.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>
/// The standard sign-in manager, except that refreshing a session first checks the session's security stamp.
/// </summary>
/// <remarks>
/// <see cref="SignInManager{TUser}.RefreshSignInAsync"/> re-issues the cookie with the account's <em>current</em>
/// stamp. Pages call it after profile and login changes. Without this check, a session the owner had just ended (by
/// resetting the password, which rotates the stamp) could post any of those forms before the stamp was next
/// validated and come away with a cookie that looks current, keeping the session indefinitely.
/// </remarks>
public sealed class StampCheckingSignInManager(
    UserManager<EssentialCSharpWebUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<EssentialCSharpWebUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<EssentialCSharpWebUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<EssentialCSharpWebUser> confirmation)
    : SignInManager<EssentialCSharpWebUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    public override async Task RefreshSignInAsync(EssentialCSharpWebUser user)
    {
        ArgumentNullException.ThrowIfNull(user);

        // The session this request arrived with, if any. (A sign-in earlier in this same request isn't in it yet,
        // so a fresh sign-in followed by a refresh is unaffected.)
        AuthenticateResult current = await Context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (current.Principal is { } principal
            && string.Equals(UserManager.GetUserId(principal), user.Id, StringComparison.Ordinal)
            && await ValidateSecurityStampAsync(principal) is null)
        {
            // The session predates a security stamp change (for example a password reset): end it instead.
            await SignOutAsync();
            return;
        }

        await base.RefreshSignInAsync(user);
    }
}
