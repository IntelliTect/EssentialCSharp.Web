using System.Runtime.ExceptionServices;
using EssentialCSharp.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EssentialCSharp.Web.Areas.Identity.Data;

/// <summary>
/// The Entity Framework user store, except that a save rejected by a unique index because another account already
/// has the email (<c>EmailIndex</c>) or the user name (<c>UserNameIndex</c>) returns Identity's usual
/// <see cref="IdentityErrorDescriber.DuplicateEmail"/> or <see cref="IdentityErrorDescriber.DuplicateUserName"/> error
/// instead of throwing and failing the request with a 500. That happens when two requests both pass Identity's
/// "already taken" check, which is a separate SELECT, at the same moment.
/// </summary>
/// <remarks>
/// Derives from <see cref="UserOnlyStore{TUser, TContext}"/> because the app registers no roles. If roles are added
/// (<c>AddRoles</c>), derive from <c>UserStore</c> instead, or the role APIs stop working.
/// </remarks>
public sealed class UniqueEmailUserStore(EssentialCSharpWebContext context, IdentityErrorDescriber? describer = null)
    : UserOnlyStore<EssentialCSharpWebUser, EssentialCSharpWebContext>(context, describer)
{
    public override async Task<IdentityResult> CreateAsync(EssentialCSharpWebUser user, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.CreateAsync(user, cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            Context.Entry(user).State = EntityState.Detached;
            return await DescribeDuplicateOrRethrowAsync(ex, user.Id, user.Email, user.NormalizedEmail, user.UserName, user.NormalizedUserName, cancellationToken);
        }
    }

    public override async Task<IdentityResult> UpdateAsync(EssentialCSharpWebUser user, CancellationToken cancellationToken = default)
    {
        try
        {
            // The base already turns DbUpdateConcurrencyException into ConcurrencyFailure.
            return await base.UpdateAsync(user, cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            string? attemptedEmail = user.Email;
            string? attemptedNormalizedEmail = user.NormalizedEmail;
            string? attemptedUserName = user.UserName;
            string? attemptedNormalizedUserName = user.NormalizedUserName;

            // Restore the stored values so the tracked entity doesn't break later saves in this request.
            try
            {
                await Context.Entry(user).ReloadAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            return await DescribeDuplicateOrRethrowAsync(
                ex, user.Id, attemptedEmail, attemptedNormalizedEmail, attemptedUserName, attemptedNormalizedUserName, cancellationToken);
        }
    }

    /// <summary>
    /// Returns DuplicateEmail or DuplicateUserName when another account holds the value the save tried to use;
    /// otherwise rethrows <paramref name="saveException"/> unchanged (also if the check itself fails).
    /// </summary>
    private async Task<IdentityResult> DescribeDuplicateOrRethrowAsync(
        DbUpdateException saveException,
        string userId,
        string? email,
        string? normalizedEmail,
        string? userName,
        string? normalizedUserName,
        CancellationToken cancellationToken)
    {
        bool emailTaken;
        bool userNameTaken;
        try
        {
            emailTaken = normalizedEmail is not null
                && await Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail && u.Id != userId, cancellationToken);
            userNameTaken = !emailTaken
                && normalizedUserName is not null
                && await Users.AnyAsync(u => u.NormalizedUserName == normalizedUserName && u.Id != userId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep the original error for diagnosis rather than whatever the follow-up query hit.
            ExceptionDispatchInfo.Capture(saveException).Throw();
            throw;
        }

        if (emailTaken)
        {
            return IdentityResult.Failed(ErrorDescriber.DuplicateEmail(email ?? string.Empty));
        }
        if (userNameTaken)
        {
            return IdentityResult.Failed(ErrorDescriber.DuplicateUserName(userName ?? string.Empty));
        }

        ExceptionDispatchInfo.Capture(saveException).Throw();
        throw new InvalidOperationException("Unreachable.");
    }
}
