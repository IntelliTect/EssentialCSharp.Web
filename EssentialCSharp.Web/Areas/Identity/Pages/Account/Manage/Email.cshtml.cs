using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Encodings.Web;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Areas.Identity.Services;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Areas.Identity.Pages.Account.Manage;

public partial class EmailModel(
    UserManager<EssentialCSharpWebUser> userManager,
    SignInManager<EssentialCSharpWebUser> signInManager,
    IdentityEmailService identityEmailService,
    ILogger<EmailModel> logger) : PageModel
{
    private readonly UserManager<EssentialCSharpWebUser> _UserManager = userManager;
    private readonly SignInManager<EssentialCSharpWebUser> _SignInManager = signInManager;

    public string? Email { get; set; }

    public bool IsEmailConfirmed { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    private InputModel? _Input;
    [BindProperty]
    public InputModel Input
    {
        get => _Input!;
        set => _Input = value ?? throw new ArgumentNullException(nameof(value));
    }

    public class InputModel
    {
        [Required]
        [EmailAddress]
        [Display(Name = "New email")]
        public string? NewEmail { get; set; }
    }

    private async Task LoadAsync(EssentialCSharpWebUser user)
    {
        string? email = await _UserManager.GetEmailAsync(user);
        Email = email;

        Input = new InputModel
        {
            NewEmail = email,
        };

        IsEmailConfirmed = await _UserManager.IsEmailConfirmedAsync(user);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        EssentialCSharpWebUser? user = await _UserManager.GetUserAsync(User);
        if (user is null)
        {
            return NotFound($"Unable to load user with ID '{_UserManager.GetUserId(User)}'.");
        }

        await LoadAsync(user);
        return Page();
    }

    public async Task<IActionResult> OnPostChangeEmailAsync()
    {
        EssentialCSharpWebUser? user = await _UserManager.GetUserAsync(User);
        if (user is null)
        {
            return NotFound($"Unable to load user with ID '{_UserManager.GetUserId(User)}'.");
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(user);
            return Page();
        }

        string? email = await _UserManager.GetEmailAsync(user);
        if (Input.NewEmail != email)
        {
            if (Input.NewEmail is null)
            {
                StatusMessage = "Please enter in a new email.";
                return RedirectToPage();
            }
            string newEmail = Input.NewEmail;
            if (!await TrySendAsync(() => identityEmailService.SendEmailChangeConfirmationAsync(user, newEmail)))
            {
                return RedirectToPage();
            }

            StatusMessage = "Confirmation link to change email sent. Please check your email. If you can't find the email, please check your spam folder.";
            return RedirectToPage();
        }

        StatusMessage = "Your email is unchanged.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSendVerificationEmailAsync()
    {
        EssentialCSharpWebUser? user = await _UserManager.GetUserAsync(User);
        if (user is null)
        {
            return NotFound($"Unable to load user with ID '{_UserManager.GetUserId(User)}'.");
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(user);
            return Page();
        }

        string? email = await _UserManager.GetEmailAsync(user);
        if (email is null)
        {
            return NotFound($"Unable to load user email with ID '{_UserManager.GetUserId(User)}'.");
        }
        if (!await TrySendAsync(() => identityEmailService.SendEmailConfirmationAsync(user, email)))
        {
            return RedirectToPage();
        }

        StatusMessage = "Verification email sent. Please check your email. If you can't find the email, please check your spam folder.";
        return RedirectToPage();
    }

    /// <summary>Sends an email. On failure sets a friendly <see cref="StatusMessage"/> and returns false.</summary>
    private async Task<bool> TrySendAsync(Func<Task> send)
    {
        try
        {
            await send();
            return true;
        }
        catch (EmailSendException)
        {
            // Do not log the exception: its inner exception can contain the recipient address. EmailSender has logged the details.
            LogEmailNotSent(logger);
            StatusMessage = EmailFailureMessages.TryAgainLater;
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A confirmation email requested from the Manage Email page could not be sent.")]
    private static partial void LogEmailNotSent(ILogger<EmailModel> logger);
}
