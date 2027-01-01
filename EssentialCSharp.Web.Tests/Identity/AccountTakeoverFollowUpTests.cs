using System.Net;
using System.Text;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Areas.Identity.Services;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Tests.Identity;

/// <summary>
/// Regression tests from the second review of the account-takeover fixes: where emailed links are sent, sessions that
/// outlive a password reset, interrupted email confirmations, and responses that reveal which emails are registered.
/// </summary>
public class AccountTakeoverFollowUpTests : IntegrationTestBase
{
    private static string Variant(string email) => email.ToUpperInvariant();

    [Test]
    public async Task PasswordResetLink_GoesToTheStoredAddress_NotTheTypedOne()
    {
        // SQL Server's default collation can match a typed address to an account whose address differs (for
        // example "ß" and "ss"); a case variant stands in for that here.
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string stored = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(stored, IdentityFlowHarness.StrongPassword);

        using HttpResponseMessage response = await harness.NewBrowser().PostFormAsync("/Identity/Account/ForgotPassword", new() { ["Input.Email"] = Variant(stored) });

        using (Assert.Multiple())
        {
            await Assert.That(harness.Email.Sent.Select(m => m.To)).IsEquivalentTo([stored]);
            await Assert.That(harness.Email.CountTo(Variant(stored))).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ResentConfirmationLink_GoesToTheStoredAddress_NotTheTypedOne()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string stored = IdentityFlowHarness.UniqueEmail("pending");
        await harness.InScopeAsync(sp => sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>()
            .CreateAsync(new EssentialCSharpWebUser { UserName = stored, Email = stored }));

        using HttpResponseMessage response = await harness.NewBrowser().PostFormAsync("/Identity/Account/ResendEmailConfirmation", new() { ["Input.Email"] = Variant(stored) });

        await Assert.That(harness.Email.Sent.Select(m => m.To)).IsEquivalentTo([stored]);
    }

    [Test]
    public async Task ExternalLoginConfirmationLink_ForAnExistingAccount_GoesToTheStoredAddress()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string stored = IdentityFlowHarness.UniqueEmail("pending");
        await harness.InScopeAsync(sp => sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>()
            .CreateAsync(new EssentialCSharpWebUser { UserName = stored, Email = stored }));
        Browser browser = harness.NewBrowser();
        browser.SetCookie(harness.CreateExternalLoginCookie("GitHub", "someone-gh-9"));

        using HttpResponseMessage response = await browser.PostFormAsync(
            "/Identity/Account/ExternalLogin?handler=Confirmation",
            new() { ["Input.Email"] = Variant(stored) },
            getUrl: "/Identity/Account/ExternalLogin?handler=Callback");

        await Assert.That(harness.Email.Sent.Select(m => m.To)).IsEquivalentTo([stored]);
    }

    [Test]
    public async Task ASessionEndedByAPasswordReset_CannotBeRenewedByPostingAForm()
    {
        // The stamp is re-checked only every minute, so right after the owner resets the password the squatter's
        // cookie is still accepted. Posting a form that refreshes the sign-in must end that session, not renew it.
        await using IdentityFlowHarness harness = new(Factory.Inner, configureServices: services =>
            services.PostConfigure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromHours(1)));
        string email = IdentityFlowHarness.UniqueEmail("owner");
        await harness.CreateConfirmedUserAsync(email, IdentityFlowHarness.StrongPassword);
        Browser squatter = harness.NewBrowser();
        await squatter.LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword);
        // The squatter loads the profile form while the session is still good...
        using HttpResponseMessage form = await squatter.GetAsync("/Identity/Account/Manage");
        string antiforgeryToken = System.Text.RegularExpressions.Regex.Match(
            await form.Content.ReadAsStringAsync(), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        // ...and posts it after the owner resets the password.
        await harness.ResetPasswordThroughPagesAsync(harness.NewBrowser(), email, IdentityFlowHarness.OtherStrongPassword);
        using HttpResponseMessage profileUpdate = await squatter.SendAsync(HttpMethod.Post, "/Identity/Account/Manage", new()
        {
            ["Input.Username"] = email,
            ["Input.FirstName"] = "Squatter",
            ["__RequestVerificationToken"] = antiforgeryToken,
        });
        using HttpResponseMessage afterwards = await squatter.GetAsync("/Identity/Account/Manage");

        using (Assert.Multiple())
        {
            await Assert.That(squatter.HasCookie(IdentityFlowHarness.ApplicationCookieName)).IsFalse();
            await Assert.That(afterwards.Headers.Location?.OriginalString).Contains("/Identity/Account/Login");
        }
    }

    [Test]
    public async Task AnInterruptedFirstConfirmation_LeavesTheAccountUnconfirmed_AndTheLinkUnusable()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string email = IdentityFlowHarness.UniqueEmail("owner");
        (string userId, string token) = await harness.InScopeAsync(async sp =>
        {
            UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
            EssentialCSharpWebUser user = new() { UserName = email, Email = email };
            await users.CreateAsync(user, IdentityFlowHarness.StrongPassword);
            return (user.Id, await users.GenerateEmailConfirmationTokenAsync(user));
        });

        // The squatter's password can't be removed this time (a dropped connection or database error midway).
        Exception? interrupted = await harness.InScopeAsync(async sp =>
        {
            using FailingRemovePasswordUserManager users = new(sp);
            AccountOwnershipService service = new(users, sp.GetRequiredService<IUserEmailStore<EssentialCSharpWebUser>>(), sp.GetRequiredService<McpApiTokenService>());
            try
            {
                await service.ConfirmEmailAsync((await users.FindByIdAsync(userId))!, token, openedInRegisteringBrowser: false, externalLoginInThisBrowser: null);
                return null;
            }
            catch (InvalidOperationException ex)
            {
                return ex;
            }
        });

        EssentialCSharpWebUser afterFailure = (await harness.FindUserAsync(email))!;
        string link = $"/Identity/Account/ConfirmEmail?userId={userId}&code={WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token))}";
        using HttpResponseMessage retry = await harness.NewBrowser().PostFormAsync(link, []);
        string retryBody = await retry.Content.ReadAsStringAsync();

        using (Assert.Multiple())
        {
            await Assert.That(interrupted).IsNotNull();
            await Assert.That(afterFailure.EmailConfirmed).IsFalse();
            await Assert.That(retryBody).Contains("Error confirming your email.");
            await Assert.That(await harness.NewBrowser().LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword)).IsFalse();
        }
    }

    [Test]
    public async Task FirstConfirmation_TurnsOffTwoFactorSetUpBeforeTheEmailWasProven()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string email = IdentityFlowHarness.UniqueEmail("owner");
        Browser registrant = harness.NewBrowser();
        using HttpResponseMessage registered = await registrant.PostFormAsync("/Identity/Account/Register", new()
        {
            ["Input.UserName"] = $"user-{Guid.NewGuid():N}",
            ["Input.FirstName"] = "Test",
            ["Input.LastName"] = "User",
            ["Input.Email"] = email,
            ["Input.Password"] = IdentityFlowHarness.StrongPassword,
            ["Input.ConfirmPassword"] = IdentityFlowHarness.StrongPassword,
        });
        await harness.InScopeAsync(async sp =>
        {
            UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
            EssentialCSharpWebUser user = (await users.FindByEmailAsync(email))!;
            await users.ResetAuthenticatorKeyAsync(user);
            return await users.SetTwoFactorEnabledAsync(user, true);
        });
        // Setting up the authenticator rotated the security stamp, so the first link no longer works; get a new one.
        using HttpResponseMessage resent = await registrant.PostFormAsync("/Identity/Account/ResendEmailConfirmation", new() { ["Input.Email"] = email });

        using HttpResponseMessage confirmed = await harness.ConfirmEmailAsync(registrant, email);
        string confirmedBody = await confirmed.Content.ReadAsStringAsync();

        await Assert.That(confirmedBody).Contains("Thank you for confirming your email");

        await Assert.That((await harness.FindUserAsync(email))!.TwoFactorEnabled).IsFalse();
    }

    [Test]
    public async Task Register_RespondsTheSameForANewAndARegisteredEmail()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string registered = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(registered, IdentityFlowHarness.StrongPassword);

        async Task<HttpResponseMessage> RegisterAsync(string email) =>
            await harness.NewBrowser().PostFormAsync("/Identity/Account/Register", new()
            {
                ["Input.UserName"] = $"user-{Guid.NewGuid():N}",
                ["Input.FirstName"] = "Test",
                ["Input.LastName"] = "User",
                ["Input.Email"] = email,
                ["Input.Password"] = IdentityFlowHarness.OtherStrongPassword,
                ["Input.ConfirmPassword"] = IdentityFlowHarness.OtherStrongPassword,
            });

        using HttpResponseMessage forRegistered = await RegisterAsync(registered);
        using HttpResponseMessage forNew = await RegisterAsync(IdentityFlowHarness.UniqueEmail("newcomer"));

        using (Assert.Multiple())
        {
            await Assert.That(forRegistered.StatusCode).IsEqualTo(forNew.StatusCode);
            await Assert.That(forRegistered.Headers.Location?.OriginalString.Split('?')[0])
                .IsEqualTo(forNew.Headers.Location?.OriginalString.Split('?')[0]);
        }
    }

    [Test]
    public async Task ResetPassword_WithABadCode_RespondsTheSameForKnownAndUnknownEmails()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string known = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(known, IdentityFlowHarness.StrongPassword);
        const string badCode = "not-a-real-reset-code";
        string page = $"/Identity/Account/ResetPassword?code={WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(badCode))}";

        async Task<(HttpStatusCode Status, bool InvalidToken)> ResetAsync(string email)
        {
            using HttpResponseMessage response = await harness.NewBrowser().PostFormAsync("/Identity/Account/ResetPassword", new()
            {
                ["Input.Email"] = email,
                ["Input.Password"] = IdentityFlowHarness.OtherStrongPassword,
                ["Input.ConfirmPassword"] = IdentityFlowHarness.OtherStrongPassword,
                ["Input.Code"] = badCode,
            }, getUrl: page);
            return (response.StatusCode, (await response.Content.ReadAsStringAsync()).Contains("Invalid token", StringComparison.Ordinal));
        }

        (HttpStatusCode Status, bool InvalidToken) forKnown = await ResetAsync(known);
        (HttpStatusCode Status, bool InvalidToken) forUnknown = await ResetAsync(IdentityFlowHarness.UniqueEmail("unknown"));

        using (Assert.Multiple())
        {
            await Assert.That(forUnknown.Status).IsEqualTo(forKnown.Status);
            await Assert.That(forUnknown.InvalidToken).IsEqualTo(forKnown.InvalidToken);
        }
    }

    [Test]
    public async Task ASessionEndedByAPasswordReset_CannotLinkAnExternalLoginThroughTheGetCallback()
    {
        // The squatter starts "link an external login" before the reset and finishes it (a GET) right after.
        await using IdentityFlowHarness harness = new(Factory.Inner, configureServices: services =>
            services.PostConfigure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromHours(1)));
        string email = IdentityFlowHarness.UniqueEmail("owner");
        string userId = await harness.CreateConfirmedUserAsync(email, IdentityFlowHarness.StrongPassword);
        Browser squatter = harness.NewBrowser();
        await squatter.LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword);
        squatter.SetCookie(harness.CreateExternalLoginCookie("GitHub", "squatter-gh-1", linkingUserId: userId));

        await harness.ResetPasswordThroughPagesAsync(harness.NewBrowser(), email, IdentityFlowHarness.OtherStrongPassword);
        using HttpResponseMessage callback = await squatter.GetAsync("/Identity/Account/Manage/ExternalLogins?handler=LinkLoginCallback");

        using (Assert.Multiple())
        {
            await Assert.That(callback.Headers.Location?.OriginalString).Contains("/Identity/Account/Login");
            await Assert.That(await harness.GetLoginsAsync(email)).IsEmpty();
        }
    }

    [Test]
    public async Task ASessionEndedByAPasswordReset_CannotEvenReadAccountPages()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner, configureServices: services =>
            services.PostConfigure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromHours(1)));
        string email = IdentityFlowHarness.UniqueEmail("owner");
        await harness.CreateConfirmedUserAsync(email, IdentityFlowHarness.StrongPassword);
        Browser squatter = harness.NewBrowser();
        await squatter.LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword);

        await harness.ResetPasswordThroughPagesAsync(harness.NewBrowser(), email, IdentityFlowHarness.OtherStrongPassword);
        using HttpResponseMessage authenticatorPage = await squatter.GetAsync("/Identity/Account/Manage/EnableAuthenticator");

        await Assert.That(authenticatorPage.Headers.Location?.OriginalString).Contains("/Identity/Account/Login");
    }

    [Test]
    public async Task Register_SetsTheSameCookiesForANewAndARegisteredEmail()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string registered = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(registered, IdentityFlowHarness.StrongPassword);

        async Task<string[]> CookieNamesSetByRegisterAsync(string email)
        {
            using HttpResponseMessage response = await harness.NewBrowser().PostFormAsync("/Identity/Account/Register", new()
            {
                ["Input.UserName"] = $"user-{Guid.NewGuid():N}",
                ["Input.FirstName"] = "Test",
                ["Input.LastName"] = "User",
                ["Input.Email"] = email,
                ["Input.Password"] = IdentityFlowHarness.OtherStrongPassword,
                ["Input.ConfirmPassword"] = IdentityFlowHarness.OtherStrongPassword,
            });
            return response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies)
                ? [.. cookies.Select(c => c.Split('=')[0]).Order(StringComparer.Ordinal)]
                : [];
        }

        string[] forRegistered = await CookieNamesSetByRegisterAsync(registered);
        string[] forNew = await CookieNamesSetByRegisterAsync(IdentityFlowHarness.UniqueEmail("newcomer"));

        await Assert.That(forRegistered).IsEquivalentTo(forNew);
    }

    [Test]
    public async Task Register_WithAnotherAccountsEmailAsTheUserName_RespondsTheSameAsWithAnUnknownOne()
    {
        // Accounts created through an external login use their email as the user name.
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string registered = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(registered, IdentityFlowHarness.StrongPassword);

        async Task<(HttpStatusCode Status, bool Taken)> RegisterWithUserNameAsync(string userName)
        {
            using HttpResponseMessage response = await harness.NewBrowser().PostFormAsync("/Identity/Account/Register", new()
            {
                ["Input.UserName"] = userName,
                ["Input.FirstName"] = "Test",
                ["Input.LastName"] = "User",
                ["Input.Email"] = IdentityFlowHarness.UniqueEmail("prober"),
                ["Input.Password"] = IdentityFlowHarness.OtherStrongPassword,
                ["Input.ConfirmPassword"] = IdentityFlowHarness.OtherStrongPassword,
            });
            return (response.StatusCode, (await response.Content.ReadAsStringAsync()).Contains("is already taken", StringComparison.Ordinal));
        }

        (HttpStatusCode Status, bool Taken) forRegistered = await RegisterWithUserNameAsync(registered);
        (HttpStatusCode Status, bool Taken) forUnknown = await RegisterWithUserNameAsync(IdentityFlowHarness.UniqueEmail("unknown"));

        using (Assert.Multiple())
        {
            await Assert.That(forRegistered).IsEqualTo(forUnknown);
            await Assert.That(forRegistered.Taken).IsFalse();
        }
    }

    // Pages that change the account's own credentials rotate the security stamp and then re-issue the cookie; ending
    // stale sessions must not sign out the person making the change.

    [Test]
    public async Task ChangingYourOwnPassword_KeepsYouSignedIn()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string email = IdentityFlowHarness.UniqueEmail("member");
        await harness.CreateConfirmedUserAsync(email, IdentityFlowHarness.StrongPassword);
        Browser member = harness.NewBrowser();
        await member.LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword);

        using HttpResponseMessage changed = await member.PostFormAsync("/Identity/Account/Manage/ChangePassword", new()
        {
            ["Input.OldPassword"] = IdentityFlowHarness.StrongPassword,
            ["Input.NewPassword"] = IdentityFlowHarness.OtherStrongPassword,
            ["Input.ConfirmPassword"] = IdentityFlowHarness.OtherStrongPassword,
        });
        await AssertStillSignedInAsync(member);
    }

    [Test]
    public async Task SettingAPasswordOnAnExternalLoginAccount_KeepsYouSignedIn()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string email = IdentityFlowHarness.UniqueEmail("github-only");
        string userId = await harness.CreateConfirmedUserAsync(email, password: null);
        await harness.InScopeAsync(async sp =>
        {
            UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
            return await users.AddLoginAsync((await users.FindByIdAsync(userId))!, new UserLoginInfo("GitHub", "member-gh-1", "GitHub"));
        });
        Browser member = harness.NewBrowser();
        member.SetCookie(harness.CreateExternalLoginCookie("GitHub", "member-gh-1"));
        using HttpResponseMessage signedIn = await member.GetAsync("/Identity/Account/ExternalLogin?handler=Callback");

        using HttpResponseMessage set = await member.PostFormAsync("/Identity/Account/Manage/SetPassword", new()
        {
            ["Input.NewPassword"] = IdentityFlowHarness.StrongPassword,
            ["Input.ConfirmPassword"] = IdentityFlowHarness.StrongPassword,
        });
        await AssertStillSignedInAsync(member);
    }

    [Test]
    public async Task RemovingYourOwnExternalLogin_KeepsYouSignedIn()
    {
        await using IdentityFlowHarness harness = new(Factory.Inner);
        string email = IdentityFlowHarness.UniqueEmail("member");
        string userId = await harness.CreateConfirmedUserAsync(email, IdentityFlowHarness.StrongPassword);
        await harness.InScopeAsync(async sp =>
        {
            UserManager<EssentialCSharpWebUser> users = sp.GetRequiredService<UserManager<EssentialCSharpWebUser>>();
            return await users.AddLoginAsync((await users.FindByIdAsync(userId))!, new UserLoginInfo("GitHub", "member-gh-2", "GitHub"));
        });
        Browser member = harness.NewBrowser();
        await member.LogInWithPasswordAsync(email, IdentityFlowHarness.StrongPassword);

        using HttpResponseMessage removed = await member.PostFormAsync(
            "/Identity/Account/Manage/ExternalLogins?handler=RemoveLogin",
            new() { ["loginProvider"] = "GitHub", ["providerKey"] = "member-gh-2" },
            getUrl: "/Identity/Account/Manage/ExternalLogins");
        await AssertStillSignedInAsync(member);
        await Assert.That(await harness.GetLoginsAsync(email)).IsEmpty();
    }

    private static async Task AssertStillSignedInAsync(Browser browser)
    {
        using HttpResponseMessage manage = await browser.GetAsync("/Identity/Account/Manage");
        await Assert.That($"{(int)manage.StatusCode} {manage.Headers.Location}").IsEqualTo("200 ");
    }

    /// <summary>A real user manager whose password removal fails, standing in for an interruption midway.</summary>
    private sealed class FailingRemovePasswordUserManager(IServiceProvider services) : UserManager<EssentialCSharpWebUser>(
        services.GetRequiredService<IUserStore<EssentialCSharpWebUser>>(),
        services.GetRequiredService<IOptions<IdentityOptions>>(),
        services.GetRequiredService<IPasswordHasher<EssentialCSharpWebUser>>(),
        services.GetServices<IUserValidator<EssentialCSharpWebUser>>(),
        services.GetServices<IPasswordValidator<EssentialCSharpWebUser>>(),
        services.GetRequiredService<ILookupNormalizer>(),
        services.GetRequiredService<IdentityErrorDescriber>(),
        services,
        services.GetRequiredService<ILogger<UserManager<EssentialCSharpWebUser>>>())
    {
        public override Task<IdentityResult> RemovePasswordAsync(EssentialCSharpWebUser user) =>
            throw new InvalidOperationException("Simulated interruption while removing the password.");
    }
}
