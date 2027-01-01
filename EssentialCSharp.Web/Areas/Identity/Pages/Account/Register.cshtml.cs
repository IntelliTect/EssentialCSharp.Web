using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Encodings.Web;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Areas.Identity.Services;
using EssentialCSharp.Web.Models;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Areas.Identity.Pages.Account;

public partial class RegisterModel(
    UserManager<EssentialCSharpWebUser> userManager,
    IUserStore<EssentialCSharpWebUser> userStore,
    SignInManager<EssentialCSharpWebUser> signInManager,
    ILogger<RegisterModel> logger,
    ICaptchaValidationService captchaValidationService,
    IOptions<CaptchaOptions> optionsAccessor,
    IUserEmailStore<EssentialCSharpWebUser> emailStore,
    IdentityEmailService identityEmailService,
    RegistrationBrowserBinding registrationBrowserBinding) : PageModel
{
    public string CaptchaSiteKey { get; } = optionsAccessor.Value.SiteKey ?? string.Empty;

    private InputModel? _Input;
    [BindProperty]
    public InputModel Input
    {
        get => _Input!;
        set => _Input = value ?? throw new ArgumentNullException(nameof(value));
    }

    public string? ReturnUrl { get; set; }

    public IList<AuthenticationScheme>? ExternalLogins { get; set; }

    public class InputModel
    {
        [Required]
        [DataType(DataType.Text)]
        [Display(Name = "User Name")]
        public string? UserName { get; set; }

        [Required]
        [DataType(DataType.Text)]
        [Display(Name = "First Name")]
        public string? FirstName { get; set; }

        [Required]
        [DataType(DataType.Text)]
        [Display(Name = "Last Name")]
        public string? LastName { get; set; }

        [Required]
        [EmailAddress]
        [Display(Name = "Email")]
        public string? Email { get; set; }

        [Required]
        [StringLength(PasswordRequirementOptions.PasswordMaximumLength, ErrorMessage = ValidationMessages.StringLengthErrorMessage, MinimumLength = PasswordRequirementOptions.PasswordMinimumLength)]
        [DataType(DataType.Password)]
        [Display(Name = "Password")]
        public string? Password { get; set; }

        [DataType(DataType.Password)]
        [Display(Name = "Confirm password")]
        [Compare("Password", ErrorMessage = "The password and confirmation password do not match.")]
        public string? ConfirmPassword { get; set; }
    }

    public async Task OnGetAsync(string? returnUrl = null)
    {
        ReturnUrl = returnUrl;
        ExternalLogins = (await signInManager.GetExternalAuthenticationSchemesAsync()).ToList();
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl = null, CancellationToken cancellationToken = default)
    {
        returnUrl ??= Url.Content("~/");
        ExternalLogins = (await signInManager.GetExternalAuthenticationSchemesAsync()).ToList();
        string? hCaptcha_response = Request.Form[CaptchaOptions.HttpPostResponseKeyName];

        if (!ModelState.IsValid)
        {
            return Page();
        }

        CaptchaValidationResult captchaResult = await captchaValidationService.ValidateAsync(
            hCaptcha_response,
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            cancellationToken);
        if (!captchaResult.ShouldProceed)
        {
            AddCaptchaValidationError(captchaResult);
            return Page();
        }

        // Accounts created through an external login use their email as the user name, so allowing any email as a
        // user name would let "user name already taken" reveal which addresses are registered.
        if (Input.UserName?.Contains('@', StringComparison.Ordinal) == true
            && !string.Equals(Input.UserName, Input.Email, StringComparison.OrdinalIgnoreCase))
        {
            ModelState.AddModelError("Input.UserName", "The user name can't be an email address, other than your own.");
            return Page();
        }

        EssentialCSharpWebUser user = CreateUser();
        user.FirstName = Input.FirstName;
        user.LastName = Input.LastName;

        await userStore.SetUserNameAsync(user, Input.UserName, cancellationToken);
        await emailStore.SetEmailAsync(user, Input.Email, cancellationToken);
        if (Input.Password is null)
        {
            LogPasswordNull(logger);
            ModelState.AddModelError(string.Empty, "Error: Password null; please enter in a password");
            return Page();
        }
        IdentityResult result = await userManager.CreateAsync(user, Input.Password);

        if (result.Succeeded)
        {
            LogUserCreatedWithPassword(logger);

            string userId = await userManager.GetUserIdAsync(user);
            // The password chosen here stays usable only if the confirmation link is opened in this browser.
            registrationBrowserBinding.Issue(HttpContext, userId);
            if (Input.Email is null)
            {
                ModelState.AddModelError(string.Empty, "Error: Email may not be null.");
                return Page();
            }
            try
            {
                await identityEmailService.SendEmailConfirmationAsync(user, returnUrl);
            }
            catch (EmailSendException)
            {
                // The account already exists, so re-showing the registration form would only produce a
                // "user name/email already taken" error. Send the user to the resend page instead.
                // Do not log the exception: its inner exception can contain the recipient address. EmailSender has logged the details.
                LogConfirmationEmailNotSent(logger);
                EmailFailureMessages.QueueAccountCreatedConfirmationNotSent(TempData);
                return RedirectToPage("ResendEmailConfirmation", new { email = Input.Email });
            }

            if (userManager.Options.SignIn.RequireConfirmedAccount)
            {
                return RedirectToPage("RegisterConfirmation", new { email = Input.Email, returnUrl = returnUrl });
            }
            else
            {
                await signInManager.SignInAsync(user, isPersistent: false);
                return LocalRedirect(returnUrl);
            }
        }
        // Answer "email already registered" exactly like a new registration, so this form can't be used to find out
        // which addresses have accounts. (The owner can sign in or reset their password.) That includes the browser
        // binding cookie a real registration sets, bound here to an ID that matches no account.
        bool userNameIsTheEmail = string.Equals(Input.UserName, Input.Email, StringComparison.OrdinalIgnoreCase);
        if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateEmail)
            || (userNameIsTheEmail && e.Code == nameof(IdentityErrorDescriber.DuplicateUserName))))
        {
            registrationBrowserBinding.Issue(HttpContext, Guid.NewGuid().ToString());
            return RedirectToPage("RegisterConfirmation", new { email = Input.Email, returnUrl = returnUrl });
        }

        foreach (IdentityError error in result.Errors)
        {
            ModelState.AddModelError(string.Empty, error.Description);
        }

        // If we got this far, something failed, redisplay form
        return Page();
    }

    private void AddCaptchaValidationError(CaptchaValidationResult captchaResult)
    {
        switch (captchaResult.Outcome)
        {
            case CaptchaValidationOutcome.Misconfigured:
                ModelState.AddModelError(string.Empty, "Captcha verification is not configured. Please contact support.");
                return;
            case CaptchaValidationOutcome.MissingToken:
                ModelState.AddModelError(string.Empty, HCaptchaErrorDetails.GetValue(HCaptchaErrorDetails.MissingInputResponse).FriendlyDescription);
                return;
            case CaptchaValidationOutcome.Unavailable:
                ModelState.AddModelError(string.Empty, "Captcha verification is temporarily unavailable. Please try again later.");
                return;
            case CaptchaValidationOutcome.Invalid when captchaResult.Response is not null:
                AddInvalidCaptchaError(captchaResult.Response);
                return;
            case CaptchaValidationOutcome.Invalid:
                LogHCaptchaInvalidOutcomeMissingResponse(logger);
                ModelState.AddModelError(string.Empty, "Captcha verification is temporarily unavailable. Please try again later.");
                return;
            default:
                LogHCaptchaUnhandledOutcome(logger, captchaResult.Outcome.ToString());
                ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
                return;
        }
    }

    private void AddInvalidCaptchaError(HCaptchaResult response)
    {
        if (response.ErrorCodes is null)
        {
            LogHCaptchaNullErrorCodes(logger);
            ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
            return;
        }

        if (response.ErrorCodes.Length == 0)
        {
            LogHCaptchaNoErrorCodes(logger);
            ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
            return;
        }

        if (response.ErrorCodes.Length > 1)
        {
            LogHCaptchaMultipleErrorCodes(logger, string.Join(", ", response.ErrorCodes));
            ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
            return;
        }

        string errorCode = response.ErrorCodes[0];
        if (!HCaptchaErrorDetails.TryGetValue(errorCode, out HCaptchaErrorDetails? details) || details is null)
        {
            LogHCaptchaUnrecognizedErrorCode(logger, errorCode);
            ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
            return;
        }

        switch (details.ErrorCode)
        {
            case HCaptchaErrorDetails.MissingInputResponse:
            case HCaptchaErrorDetails.InvalidInputResponse:
            case HCaptchaErrorDetails.InvalidOrAlreadySeenResponse:
            case HCaptchaErrorDetails.BadRequest:
                ModelState.AddModelError(string.Empty, details.FriendlyDescription);
                LogHCaptchaErrorCode(logger, details.ToString());
                return;
            case HCaptchaErrorDetails.MissingInputSecret:
            case HCaptchaErrorDetails.InvalidInputSecret:
            case HCaptchaErrorDetails.NotUsingDummyPasscode:
            case HCaptchaErrorDetails.SitekeySecretMismatch:
                LogHCaptchaCriticalErrorCode(logger, details.ToString());
                ModelState.AddModelError(string.Empty, "Captcha verification is temporarily unavailable. Please try again later.");
                return;
            default:
                LogHCaptchaUnknownErrorCode(logger, details.ErrorCode);
                ModelState.AddModelError(string.Empty, "Captcha verification failed. Please try again.");
                return;
        }
    }

    private EssentialCSharpWebUser CreateUser()
    {
        try
        {
            return new EssentialCSharpWebUser();
        }
        catch
        {
            throw new InvalidOperationException($"Can't create an instance of '{nameof(EssentialCSharpWebUser)}'. " +
                $"Ensure that '{nameof(EssentialCSharpWebUser)}' is not an abstract class and has a parameterless constructor, or alternatively " +
                $"override the register page in /Areas/Identity/Pages/Account/Register.cshtml");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Password null; please enter in a password")]
    private static partial void LogPasswordNull(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The confirmation email could not be sent after registration; redirecting the user to resend it.")]
    private static partial void LogConfirmationEmailNotSent(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "User created a new account with password.")]
    private static partial void LogUserCreatedWithPassword(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha determined the passcode is not valid with zero error codes")]
    private static partial void LogHCaptchaNoErrorCodes(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha returned multiple error codes: {ErrorCodes}")]
    private static partial void LogHCaptchaMultipleErrorCodes(ILogger<RegisterModel> logger, string errorCodes);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha returned null error codes with Success=false")]
    private static partial void LogHCaptchaNullErrorCodes(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "HCaptcha returned error code: {ErrorDetails}")]
    private static partial void LogHCaptchaErrorCode(ILogger<RegisterModel> logger, string errorDetails);

    [LoggerMessage(Level = LogLevel.Critical, Message = "HCaptcha returned error code: {ErrorDetails}")]
    private static partial void LogHCaptchaCriticalErrorCode(ILogger<RegisterModel> logger, string errorDetails);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha returned unknown error code: {ErrorCode}")]
    private static partial void LogHCaptchaUnknownErrorCode(ILogger<RegisterModel> logger, string? errorCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha returned unrecognized error code: {ErrorCode}")]
    private static partial void LogHCaptchaUnrecognizedErrorCode(ILogger<RegisterModel> logger, string errorCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha invalid outcome did not include response payload")]
    private static partial void LogHCaptchaInvalidOutcomeMissingResponse(ILogger<RegisterModel> logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "HCaptcha returned unhandled non-proceeding outcome: {Outcome}")]
    private static partial void LogHCaptchaUnhandledOutcome(ILogger<RegisterModel> logger, string outcome);
}
