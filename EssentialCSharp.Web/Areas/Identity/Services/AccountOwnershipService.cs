using System.Text.Json;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Identity;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>What happened when someone opened an email confirmation link.</summary>
public enum EmailConfirmationStatus
{
    /// <summary>The token was invalid or expired; nothing changed.</summary>
    Failed,
    /// <summary>The email is confirmed and the account can sign in as before.</summary>
    Confirmed,
    /// <summary>The email is confirmed and the waiting external login was linked.</summary>
    ExternalLoginLinked,
    /// <summary>The email is confirmed, but the account has no usable way to sign in: the person must choose a password.</summary>
    ChoosePassword,
    /// <summary>The email is confirmed; the external login must be linked by signing in with the provider again.</summary>
    SignInWithProviderAgain,
}

/// <param name="Status">The outcome.</param>
/// <param name="ProviderName">The external provider involved, for <see cref="EmailConfirmationStatus.ExternalLoginLinked"/> and <see cref="EmailConfirmationStatus.SignInWithProviderAgain"/>.</param>
/// <param name="PasswordResetToken">For <see cref="EmailConfirmationStatus.ChoosePassword"/>: a token the person can use to set a password.</param>
public sealed record EmailConfirmationResult(EmailConfirmationStatus Status, string? ProviderName = null, string? PasswordResetToken = null);

public interface IAccountOwnershipService
{
    /// <summary>
    /// Records the external login that asked to use this account. It is linked only by
    /// <see cref="ConfirmEmailAsync"/>, when the emailed link is opened in a browser that still holds the same login.
    /// </summary>
    Task<IdentityResult> SetPendingExternalLoginAsync(EssentialCSharpWebUser user, UserLoginInfo login);

    /// <summary>True when the account has neither a password nor an external login.</summary>
    Task<bool> HasNoSignInMethodAsync(EssentialCSharpWebUser user);

    /// <summary>
    /// Confirms the email with <paramref name="token"/>. On the first confirmation everything attached to the account
    /// before the mailbox was proven is removed, including a registration password unless
    /// <paramref name="openedInRegisteringBrowser"/>. A pending external login is linked only if it matches
    /// <paramref name="externalLoginInThisBrowser"/>.
    /// </summary>
    Task<EmailConfirmationResult> ConfirmEmailAsync(
        EssentialCSharpWebUser user,
        string token,
        bool openedInRegisteringBrowser,
        UserLoginInfo? externalLoginInThisBrowser,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Call when someone has just proven control of the account's email (first confirmation or a password reset).
    /// Removes every external login, the pending external login and every MCP token, because any of them may have
    /// been added by someone else before that proof; clears lockout caused by other people's guesses; and rotates the
    /// security stamp so existing sessions end.
    /// </summary>
    Task SecureAccountAfterOwnershipProofAsync(EssentialCSharpWebUser user, CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps credentials off an account until the person adding them has proven they control the account's email
/// address, and clears anything attached before that proof. Without this, someone who registers (or links an
/// external login to) an address they don't own keeps a way in after the real owner confirms or resets it.
/// </summary>
public sealed class AccountOwnershipService(
    UserManager<EssentialCSharpWebUser> userManager,
    IUserEmailStore<EssentialCSharpWebUser> emailStore,
    McpApiTokenService mcpApiTokenService) : IAccountOwnershipService
{
    // Stored in AspNetUserTokens. The bracketed provider name cannot collide with a real external provider.
    internal const string PendingExternalLoginTokenProvider = "[EssentialCSharpPendingExternalLogin]";
    internal const string PendingExternalLoginTokenName = "Login";

    public Task<IdentityResult> SetPendingExternalLoginAsync(EssentialCSharpWebUser user, UserLoginInfo login)
    {
        ArgumentNullException.ThrowIfNull(login);
        string value = JsonSerializer.Serialize(new PendingExternalLogin(login.LoginProvider, login.ProviderKey, login.ProviderDisplayName));
        return userManager.SetAuthenticationTokenAsync(user, PendingExternalLoginTokenProvider, PendingExternalLoginTokenName, value);
    }

    public async Task<bool> HasNoSignInMethodAsync(EssentialCSharpWebUser user) =>
        !await userManager.HasPasswordAsync(user)
        && (await userManager.GetLoginsAsync(user)).Count == 0;

    public async Task<EmailConfirmationResult> ConfirmEmailAsync(
        EssentialCSharpWebUser user,
        string token,
        bool openedInRegisteringBrowser,
        UserLoginInfo? externalLoginInThisBrowser,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        // Check the token without confirming yet. The email is marked confirmed only after the cleanup below, so a
        // request that stops partway (a dropped connection, a transient database error) leaves the account
        // unconfirmed and still locked down, never confirmed with someone else's password on it. The cleanup
        // rotates the security stamp, which invalidates this token: finishing an interrupted confirmation needs a
        // new link, and the cleanup simply runs again.
        bool tokenValid = await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.EmailConfirmationTokenProvider,
            UserManager<EssentialCSharpWebUser>.ConfirmEmailTokenPurpose,
            token);
        if (!tokenValid)
        {
            return new EmailConfirmationResult(EmailConfirmationStatus.Failed);
        }

        // Past this point, don't give up halfway because the browser went away.
        _ = cancellationToken;
        CancellationToken uninterrupted = CancellationToken.None;

        bool firstConfirmation = !user.EmailConfirmed;
        PendingExternalLogin? pending = await GetPendingExternalLoginAsync(user);

        bool passwordRemoved = false;
        if (firstConfirmation)
        {
            await SecureAccountAfterOwnershipProofAsync(user, uninterrupted);

            // Nobody could sign in before the email was confirmed, so any second factor was set up by whoever
            // created the account, not by the mailbox owner.
            ThrowIfFailed(await userManager.SetTwoFactorEnabledAsync(user, false), "turn off two-factor authentication");
            ThrowIfFailed(await userManager.ResetAuthenticatorKeyAsync(user), "reset the authenticator key");
            _ = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 0);

            // The password was chosen by whoever registered. Unless the link was opened in that browser, don't
            // let it unlock the account: the mailbox owner chooses their own.
            if (!openedInRegisteringBrowser && await userManager.HasPasswordAsync(user))
            {
                ThrowIfFailed(await userManager.RemovePasswordAsync(user), "remove the registration password");
                passwordRemoved = true;
            }
        }

        // Link a login that was waiting for this confirmation, but only if this browser holds that same login.
        bool linked = pending is not null
            && externalLoginInThisBrowser is not null
            && string.Equals(pending.LoginProvider, externalLoginInThisBrowser.LoginProvider, StringComparison.Ordinal)
            && string.Equals(pending.ProviderKey, externalLoginInThisBrowser.ProviderKey, StringComparison.Ordinal)
            && (await userManager.AddLoginAsync(user, externalLoginInThisBrowser)).Succeeded;
        await userManager.RemoveAuthenticationTokenAsync(user, PendingExternalLoginTokenProvider, PendingExternalLoginTokenName);

        if (!user.EmailConfirmed)
        {
            // Last, once nothing that predates the mailbox proof is left on the account.
            await emailStore.SetEmailConfirmedAsync(user, true, uninterrupted);
            ThrowIfFailed(await userManager.UpdateAsync(user), "mark the email confirmed");
        }

        string? providerName = pending?.ProviderDisplayName ?? pending?.LoginProvider;
        if (linked)
        {
            return new EmailConfirmationResult(EmailConfirmationStatus.ExternalLoginLinked, providerName);
        }
        if (await HasNoSignInMethodAsync(user))
        {
            if (pending is not null && !passwordRemoved)
            {
                return new EmailConfirmationResult(EmailConfirmationStatus.SignInWithProviderAgain, providerName);
            }

            // Generated last, after every security-stamp change above, so the token stays valid.
            return new EmailConfirmationResult(
                EmailConfirmationStatus.ChoosePassword,
                PasswordResetToken: await userManager.GeneratePasswordResetTokenAsync(user));
        }
        return new EmailConfirmationResult(EmailConfirmationStatus.Confirmed);
    }

    public async Task SecureAccountAfterOwnershipProofAsync(EssentialCSharpWebUser user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        foreach (UserLoginInfo login in await userManager.GetLoginsAsync(user))
        {
            ThrowIfFailed(await userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey), $"remove the {login.LoginProvider} login");
        }
        ThrowIfFailed(
            await userManager.RemoveAuthenticationTokenAsync(user, PendingExternalLoginTokenProvider, PendingExternalLoginTokenName),
            "remove the pending external login");

        await mcpApiTokenService.RevokeAllTokensAsync(user.Id, cancellationToken);

        ThrowIfFailed(await userManager.SetLockoutEndDateAsync(user, null), "clear the lockout");
        ThrowIfFailed(await userManager.ResetAccessFailedCountAsync(user), "reset the failed sign-in count");
        ThrowIfFailed(await userManager.UpdateSecurityStampAsync(user), "rotate the security stamp");

        // Again after the stamp change: a request that passed its session check just before the rotation could have
        // created a token after the first revocation.
        await mcpApiTokenService.RevokeAllTokensAsync(user.Id, cancellationToken);
    }

    private async Task<PendingExternalLogin?> GetPendingExternalLoginAsync(EssentialCSharpWebUser user)
    {
        string? value = await userManager.GetAuthenticationTokenAsync(user, PendingExternalLoginTokenProvider, PendingExternalLoginTokenName);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PendingExternalLogin>(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ThrowIfFailed(IdentityResult result, string action)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException($"Could not {action}: {string.Join("; ", result.Errors.Select(e => e.Description))}");
        }
    }

    private sealed record PendingExternalLogin(string LoginProvider, string ProviderKey, string? ProviderDisplayName);
}
