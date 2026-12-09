using System.Text;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Areas.Identity.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;

namespace EssentialCSharp.Web.Areas.Identity.Pages.Account;

/// <summary>
/// Opening the emailed link (GET) only shows a "Confirm my email" button. Confirming changes the account (it can
/// remove a password and logins), so it happens on the antiforgery-protected POST: mail scanners and link
/// prefetchers that open the link must not trigger it.
/// </summary>
public class ConfirmEmailModel(
    UserManager<EssentialCSharpWebUser> userManager,
    SignInManager<EssentialCSharpWebUser> signInManager,
    IAccountOwnershipService accountOwnershipService,
    RegistrationBrowserBinding registrationBrowserBinding) : PageModel
{
    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? UserId { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    /// <summary>Set when the person confirming must choose a password before the account can be used.</summary>
    public string? SetPasswordUrl { get; set; }

    /// <summary>True once the POST has run, so the page shows the result instead of the button.</summary>
    public bool Submitted { get; set; }

    public IActionResult OnGet() =>
        UserId is null || Code is null ? RedirectToPage("/Index") : Page();

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken = default)
    {
        if (UserId is null || Code is null)
        {
            return RedirectToPage("/Index");
        }

        EssentialCSharpWebUser? user = await userManager.FindByIdAsync(UserId);
        if (user is null)
        {
            return NotFound($"Unable to load user with ID '{UserId}'.");
        }

        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(Code));
        }
        catch (FormatException)
        {
            token = string.Empty;
        }

        ExternalLoginInfo? externalLogin = await signInManager.GetExternalLoginInfoAsync();
        EmailConfirmationResult result = await accountOwnershipService.ConfirmEmailAsync(
            user,
            token,
            openedInRegisteringBrowser: registrationBrowserBinding.IsBoundTo(HttpContext, user.Id),
            externalLogin,
            cancellationToken);

        Submitted = true;
        if (result.Status != EmailConfirmationStatus.Failed)
        {
            registrationBrowserBinding.Clear(HttpContext);
        }

        switch (result.Status)
        {
            case EmailConfirmationStatus.Failed:
                StatusMessage = "Error confirming your email.";
                break;
            case EmailConfirmationStatus.ExternalLoginLinked:
                await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
                StatusMessage = $"Thank you for confirming your email. Your {result.ProviderName} account is linked, so you can now log in with it.";
                break;
            case EmailConfirmationStatus.SignInWithProviderAgain:
                StatusMessage = $"Thank you for confirming your email. To finish, log in with {result.ProviderName} again and "
                    + "register with this email; then open the new link in that same browser.";
                break;
            case EmailConfirmationStatus.ChoosePassword:
                SetPasswordUrl = Url.Page(
                    "./ResetPassword",
                    pageHandler: null,
                    values: new { code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(result.PasswordResetToken!)) });
                StatusMessage = "Thank you for confirming your email. To finish, choose a password for your account. "
                    + "(If you registered on another device, this keeps the account safe in case someone else chose your password.)";
                break;
            default:
                StatusMessage = "Thank you for confirming your email.";
                break;
        }

        return Page();
    }
}
