using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace EssentialCSharp.Web.Services;

/// <summary>
/// Turns a chat backend response ID into an opaque continuation token bound to the user it was issued to, and back.
/// </summary>
/// <remarks>
/// The browser only ever sees the token. A continuation is accepted only when the token unprotects, hasn't expired,
/// and names the signed-in user, so one user can't continue another user's conversation. The check needs no
/// server-side state: Data Protection keys are shared through the database, so it holds across restarts and
/// replicas, where the previous in-memory ownership cache let any ID through on a cache miss.
/// </remarks>
public sealed class ChatConversationTokenService(IDataProtectionProvider dataProtectionProvider)
{
    private const string Purpose = "EssentialCSharp.Web.Chat.ConversationToken.v1";

    /// <summary>How long a conversation can be continued after its latest response.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    private readonly ITimeLimitedDataProtector _Protector =
        dataProtectionProvider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    public string Protect(string userId, string responseId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(responseId);
        return _Protector.Protect($"{userId}\n{responseId}", Lifetime);
    }

    /// <summary>
    /// Returns the response ID inside <paramref name="token"/> when it was issued to <paramref name="userId"/> and is
    /// still valid; otherwise false. Fails closed.
    /// </summary>
    public bool TryGetResponseId(string userId, string token, out string? responseId)
    {
        responseId = null;
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(token))
        {
            return false;
        }

        string payload;
        try
        {
            payload = _Protector.Unprotect(token);
        }
        catch (CryptographicException)
        {
            // Tampered, expired, issued for another purpose, or not a token at all.
            return false;
        }

        int separator = payload.IndexOf('\n', StringComparison.Ordinal);
        if (separator <= 0
            || separator == payload.Length - 1
            || !string.Equals(payload[..separator], userId, StringComparison.Ordinal))
        {
            return false;
        }

        responseId = payload[(separator + 1)..];
        return true;
    }
}
