using System.ComponentModel.DataAnnotations;

namespace EssentialCSharp.Web.Controllers;

public class ChatMessageRequest
{
    [Required]
    [StringLength(500)]
    public string Message { get; set; } = string.Empty;
    /// <summary>The continuation token returned with the previous response (not a raw backend response ID).</summary>
    [StringLength(1000)]
    public string? PreviousResponseId { get; set; }
    public bool EnableContextualSearch { get; set; } = true;
    /// <summary>
    /// hCaptcha token obtained from the client-side invisible widget.
    /// Required when <c>CaptchaOptions.SecretKey</c> is configured; ignored otherwise.
    /// </summary>
    public string? CaptchaResponse { get; set; }
}
