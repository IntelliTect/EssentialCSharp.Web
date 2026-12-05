using System.IO;
using System.Security.Claims;
using System.Text.Json;
using EssentialCSharp.Chat.Common.Services;
using EssentialCSharp.Web.Models;
using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EssentialCSharp.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
[EnableRateLimiting("ChatEndpoint")]
[IgnoreAntiforgeryToken]
public partial class ChatController : ControllerBase
{
    private const string ContentFilteredErrorCode = "content_filtered";
    private const string ContentFilteredErrorMessage =
        "This request could not be completed because it did not meet the content safety policy.";

    private readonly IChatCompletionService _ChatService;
    private readonly ChatConversationTokenService _ConversationTokens;
    private readonly ICaptchaValidationService _CaptchaValidationService;
    private readonly ILogger<ChatController> _Logger;

    public ChatController(ILogger<ChatController> logger, IChatCompletionService chatService,
        ChatConversationTokenService conversationTokens,
        ICaptchaValidationService captchaValidationService)
    {
        _ChatService = chatService;
        _ConversationTokens = conversationTokens;
        _CaptchaValidationService = captchaValidationService;
        _Logger = logger;
    }

    [HttpPost("message")]
    public async Task<IActionResult> SendMessage([FromBody] ChatMessageRequest request, CancellationToken cancellationToken = default)
    {
        request.Message = request.Message.Trim();
        if (string.IsNullOrEmpty(request.Message))
            return BadRequest(new { error = "Message cannot be empty." });

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        CaptchaValidationResult captchaValidation = await _CaptchaValidationService.ValidateAsync(request.CaptchaResponse, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        if (!captchaValidation.ShouldProceed)
        {
            return HandleCaptchaValidationFailure(captchaValidation);
        }

        if (!TryGetPreviousResponseId(userId, request, out string? previousResponseId))
            return BadRequest(new { error = "Invalid conversation context." });

        if (!_ChatService.IsAvailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Chat service unavailable", errorCode = "chat_unavailable" });

        if (request.EnableContextualSearch && !_ChatService.SupportsContextualSearch)
            return BadRequest(new { error = "Contextual search is not supported by the selected chat backend.", errorCode = "contextual_search_unsupported" });

        try
        {
            var (response, responseId) = await _ChatService.GetChatCompletion(
                prompt: request.Message,
                previousResponseId: previousResponseId,
                enableContextualSearch: request.EnableContextualSearch,
                endUserId: userId,
                cancellationToken: cancellationToken);

            return Ok(new ChatMessageResponse
            {
                Response = response,
                ResponseId = _ConversationTokens.Protect(userId, responseId),
                Timestamp = DateTime.UtcNow
            });
        }
        catch (ChatContentFilteredException)
        {
            return UnprocessableEntity(new
            {
                error = ContentFilteredErrorMessage,
                errorCode = ContentFilteredErrorCode
            });
        }
        catch (ConversationContextLimitExceededException)
        {
            return BadRequest(new { error = "This conversation has grown too long. Please start a new one.", errorCode = "context_limit_exceeded" });
        }
        catch (ChatBackendUnavailableException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Chat service unavailable", errorCode = "chat_unavailable" });
        }
    }

    [HttpPost("stream")]
    public async Task StreamMessage([FromBody] ChatMessageRequest request, CancellationToken cancellationToken = default)
    {
        request.Message = request.Message.Trim();
        if (string.IsNullOrEmpty(request.Message))
        {
            Response.StatusCode = 400;
            await Response.WriteAsJsonAsync(new { error = "Message cannot be empty." }, cancellationToken);
            return;
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            Response.StatusCode = 401;
            await Response.WriteAsJsonAsync(new { error = "Unauthorized." }, cancellationToken);
            return;
        }

        CaptchaValidationResult captchaValidation = await _CaptchaValidationService.ValidateAsync(request.CaptchaResponse, HttpContext.Connection.RemoteIpAddress?.ToString(), cancellationToken);
        if (!captchaValidation.ShouldProceed)
        {
            await HandleCaptchaValidationFailureAsync(captchaValidation, cancellationToken);
            return;
        }

        if (!TryGetPreviousResponseId(userId, request, out string? previousResponseId))
        {
            Response.StatusCode = 400;
            await Response.WriteAsJsonAsync(new { error = "Invalid conversation context." }, cancellationToken);
            return;
        }

        if (!_ChatService.IsAvailable)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.ContentType = "application/json";
            await Response.WriteAsJsonAsync(new { error = "Chat service unavailable", errorCode = "chat_unavailable" }, cancellationToken);
            return;
        }

        if (request.EnableContextualSearch && !_ChatService.SupportsContextualSearch)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            Response.ContentType = "application/json";
            await Response.WriteAsJsonAsync(new { error = "Contextual search is not supported by the selected chat backend.", errorCode = "contextual_search_unsupported" }, cancellationToken);
            return;
        }

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";

        try
        {
            await foreach (var (text, responseId) in _ChatService.GetChatCompletionStream(
                prompt: request.Message,
                previousResponseId: previousResponseId,
                enableContextualSearch: request.EnableContextualSearch,
                endUserId: userId,
                cancellationToken: cancellationToken))
            {
                if (!string.IsNullOrEmpty(text))
                {
                    var eventData = JsonSerializer.Serialize(new { type = "text", data = text });
                    await Response.WriteAsync($"data: {eventData}\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                }

                if (!string.IsNullOrEmpty(responseId))
                {
                    // Every response ID (one per API call leg: the initial request and each tool-call
                    // continuation) reaches the client only as a token bound to this user.
                    var eventData = JsonSerializer.Serialize(new { type = "responseId", data = _ConversationTokens.Protect(userId, responseId) });
                    await Response.WriteAsync($"data: {eventData}\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                }
            }

            await Response.WriteAsync("data: [DONE]\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
            {
                LogChatStreamCancelled(_Logger, User.Identity?.Name);
                return;
            }

            throw;
        }
        catch (ChatContentFilteredException)
        {
            if (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
                return;

            if (!Response.HasStarted)
            {
                Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                Response.ContentType = "application/json";
                await Response.WriteAsJsonAsync(new
                {
                    error = ContentFilteredErrorMessage,
                    errorCode = ContentFilteredErrorCode
                }, cancellationToken);
                return;
            }

            try
            {
                var eventData = JsonSerializer.Serialize(new
                {
                    type = "error",
                    message = ContentFilteredErrorMessage,
                    errorCode = ContentFilteredErrorCode
                });
                await Response.WriteAsync($"data: {eventData}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
            catch (Exception writeException) when (writeException is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The stream cannot deliver a moderation event after the client disconnects.
            }
        }
        catch (ConversationContextLimitExceededException ex)
        {
            if (!Response.HasStarted)
            {
                if (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
                    return;

                Response.StatusCode = 400;
                Response.ContentType = "application/json";
                try
                {
                    var writeCancellationToken =
                        cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested
                            ? CancellationToken.None
                            : cancellationToken;
                    await Response.WriteAsJsonAsync(new { error = "This conversation has grown too long. Please start a new one.", errorCode = "context_limit_exceeded" }, writeCancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
                {
                }
                catch (IOException) when (HttpContext.RequestAborted.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException) when (HttpContext.RequestAborted.IsCancellationRequested)
                {
                }
            }
            else
            {
                LogChatStreamErrorMidStream(_Logger, ex, User.Identity?.Name);
                try
                {
                    await Response.WriteAsync("data: {\"type\":\"error\",\"message\":\"This conversation has grown too long. Please start a new one.\",\"errorCode\":\"context_limit_exceeded\"}\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                }
                catch (Exception writeException) when (writeException is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // Client disconnects mid-stream are expected; don't mask the original exception.
                }
            }
        }
        catch (ChatBackendUnavailableException ex) when (!Response.HasStarted)
        {
            LogChatStreamErrorBeforeResponseStarted(_Logger, ex, User.Identity?.Name);
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.ContentType = "application/json";
            await Response.WriteAsJsonAsync(new { error = "Chat service unavailable", errorCode = ex.ErrorCode }, cancellationToken);
        }
        catch (ChatBackendUnavailableException ex)
        {
            LogChatStreamErrorMidStream(_Logger, ex, User.Identity?.Name);
            try
            {
                var eventData = JsonSerializer.Serialize(new { type = "error", message = "Chat service unavailable", errorCode = ex.ErrorCode });
                await Response.WriteAsync($"data: {eventData}\n\n", CancellationToken.None);
                await Response.Body.FlushAsync(CancellationToken.None);
            }
            catch (Exception writeException) when (writeException is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
        catch (Exception ex) when (!Response.HasStarted)
        {
            LogChatStreamErrorBeforeResponseStarted(_Logger, ex, User.Identity?.Name);
            if (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
                return;

            Response.StatusCode = 500;
            Response.ContentType = "application/json";
            try
            {
                await Response.WriteAsJsonAsync(new { error = "Chat service unavailable" }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || HttpContext.RequestAborted.IsCancellationRequested)
            {
            }
            catch (IOException) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
            }
        }
        catch (Exception ex)
        {
            LogChatStreamErrorMidStream(_Logger, ex, User.Identity?.Name);
            try
            {
                await Response.WriteAsync("data: {\"type\":\"error\",\"message\":\"Stream interrupted\"}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
            catch (Exception writeException) when (writeException is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Resolves the client's continuation token to the backend response ID. A missing token starts a new conversation;
    /// a token that is invalid, expired or issued to another user is rejected.
    /// </summary>
    private bool TryGetPreviousResponseId(string userId, ChatMessageRequest request, out string? previousResponseId)
    {
        previousResponseId = null;
        string? token = request.PreviousResponseId?.Trim();
        return string.IsNullOrEmpty(token) || _ConversationTokens.TryGetResponseId(userId, token, out previousResponseId);
    }

    private IActionResult HandleCaptchaValidationFailure(CaptchaValidationResult captchaValidation)
    {
        return captchaValidation.Outcome switch
        {
            CaptchaValidationOutcome.Misconfigured or CaptchaValidationOutcome.Unavailable => LogAndReturn503(),
            CaptchaValidationOutcome.Invalid => LogInvalidAndReturn403(),
            _ => StatusCode(403, new { error = "Human verification required.", errorCode = "captcha_failed" })
        };

        IActionResult LogAndReturn503()
        {
            LogCaptchaUnavailable(captchaValidation.Outcome);
            return StatusCode(503, CaptchaUnavailableResponseBody);
        }

        IActionResult LogInvalidAndReturn403()
        {
            LogCaptchaValidationFailed(_Logger, string.Join(',', captchaValidation.Response?.ErrorCodes ?? []));
            return StatusCode(403, new { error = "Human verification required.", errorCode = "captcha_failed" });
        }
    }

    private async Task HandleCaptchaValidationFailureAsync(CaptchaValidationResult captchaValidation, CancellationToken cancellationToken)
    {
        switch (captchaValidation.Outcome)
        {
            case CaptchaValidationOutcome.Misconfigured:
            case CaptchaValidationOutcome.Unavailable:
                LogCaptchaUnavailable(captchaValidation.Outcome);
                Response.StatusCode = 503;
                await Response.WriteAsJsonAsync(CaptchaUnavailableResponseBody, cancellationToken);
                break;

            case CaptchaValidationOutcome.Invalid:
                LogCaptchaValidationFailed(_Logger, string.Join(',', captchaValidation.Response?.ErrorCodes ?? []));
                Response.StatusCode = 403;
                await Response.WriteAsJsonAsync(new { error = "Human verification required.", errorCode = "captcha_failed" }, cancellationToken);
                break;

            default:
                Response.StatusCode = 403;
                await Response.WriteAsJsonAsync(new { error = "Human verification required.", errorCode = "captcha_failed" }, cancellationToken);
                break;
        }
    }

    private static readonly object CaptchaUnavailableResponseBody = new
    {
        error = "Human verification is temporarily unavailable. Please try again later.",
        errorCode = "captcha_unavailable"
    };

    private void LogCaptchaUnavailable(CaptchaValidationOutcome outcome)
    {
        if (outcome == CaptchaValidationOutcome.Unavailable)
            LogCaptchaServiceUnavailable(_Logger);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "hCaptcha service unavailable during chat request — failing closed (503)")]
    private static partial void LogCaptchaServiceUnavailable(ILogger<ChatController> logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "hCaptcha validation failed for chat request — error codes: {ErrorCodes}")]
    private static partial void LogCaptchaValidationFailed(ILogger<ChatController> logger, string errorCodes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Chat stream cancelled for user {User}")]
    private static partial void LogChatStreamCancelled(ILogger<ChatController> logger, string? user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chat streaming error before response started for user {User}")]
    private static partial void LogChatStreamErrorBeforeResponseStarted(ILogger<ChatController> logger, Exception exception, string? user);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chat streaming error mid-stream for user {User}")]
    private static partial void LogChatStreamErrorMidStream(ILogger<ChatController> logger, Exception exception, string? user);
}
