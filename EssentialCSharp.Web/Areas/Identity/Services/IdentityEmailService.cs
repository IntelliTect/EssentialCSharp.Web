using System.Text;
using System.Text.Encodings.Web;
using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace EssentialCSharp.Web.Areas.Identity.Services;

/// <summary>
/// Sends the Identity emails that carry a token link (email confirmation, password reset, email change).
/// Links take their origin from the configured <see cref="SiteSettings.BaseUrl"/>, never from the request's
/// <c>Host</c> header, so a forged <c>Host</c> can't make the app email a token to another site.
/// </summary>
/// <remarks>
/// Confirmation and reset links go only to the address stored on the account, never to the address someone typed:
/// the database may match a typed address to an account it isn't (for example "ß" and "ss" compare equal under a
/// case-insensitive SQL Server collation, while Identity's normalizer keeps them apart).
/// Throws <see cref="EmailSendException"/> when the email can't be sent; callers decide what to show.
/// </remarks>
public sealed class IdentityEmailService(
    UserManager<EssentialCSharpWebUser> userManager,
    IEmailSender emailSender,
    LinkGenerator linkGenerator,
    IOptions<SiteSettings> siteSettings)
{
    public async Task SendEmailConfirmationAsync(
        EssentialCSharpWebUser user,
        string? returnUrl = null,
        string? additionalHtml = null)
    {
        string toEmail = StoredEmail(user);
        string code = Encode(await userManager.GenerateEmailConfirmationTokenAsync(user));
        string link = PageLink("/Account/ConfirmEmail", new { area = "Identity", userId = user.Id, code, returnUrl });
        string body = $"Please confirm your account by <a href='{HtmlEncoder.Default.Encode(link)}'>clicking here</a>.";
        await emailSender.SendEmailAsync(toEmail, "Confirm your email", additionalHtml is null ? body : $"{body} {additionalHtml}");
    }

    public async Task SendPasswordResetAsync(EssentialCSharpWebUser user)
    {
        string toEmail = StoredEmail(user);
        string code = Encode(await userManager.GeneratePasswordResetTokenAsync(user));
        string link = PageLink("/Account/ResetPassword", new { area = "Identity", code });
        await emailSender.SendEmailAsync(
            toEmail,
            "Reset Password",
            $"Please reset your password by <a href='{HtmlEncoder.Default.Encode(link)}'>clicking here</a>.");
    }

    public async Task SendEmailChangeConfirmationAsync(EssentialCSharpWebUser user, string newEmail)
    {
        string code = Encode(await userManager.GenerateChangeEmailTokenAsync(user, newEmail));
        string link = PageLink("/Account/ConfirmEmailChange", new { area = "Identity", userId = user.Id, email = newEmail, code });
        await emailSender.SendEmailAsync(
            newEmail,
            "Confirm your email change",
            "Someone asked to change the email address of an Essential C# account to this address. If that was you, "
            + $"<a href='{HtmlEncoder.Default.Encode(link)}'>click here</a> while logged in to that account to confirm the change. "
            + "If it wasn't you, ignore this email: the address is not changed unless the link is opened by the account's owner.");
    }

    private string PageLink(string page, object values)
    {
        if (!Uri.TryCreate(siteSettings.Value.BaseUrl, UriKind.Absolute, out Uri? baseUri))
        {
            throw new InvalidOperationException(
                $"{SiteSettings.SectionName}:{nameof(SiteSettings.BaseUrl)} must be an absolute URL to generate email links.");
        }

        return linkGenerator.GetUriByPage(page, handler: null, values, baseUri.Scheme, new HostString(baseUri.Authority))
            ?? throw new InvalidOperationException($"Could not generate a link to the {page} page.");
    }

    private static string StoredEmail(EssentialCSharpWebUser user) =>
        string.IsNullOrWhiteSpace(user.Email)
            ? throw new InvalidOperationException("The account has no email address to send to.")
            : user.Email;

    private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
}
