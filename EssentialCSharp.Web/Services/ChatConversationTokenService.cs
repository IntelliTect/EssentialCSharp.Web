using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace EssentialCSharp.Web.Services;

/// <summary>
/// Turns a chat backend response ID into an opaque continuation token bound to the user it was issued to, and back.
/// </summary>
/// <remarks>
/// The browser only ever sees the token. The user binding comes from the protector's purpose: each token is protected
/// with a sub-purpose of the user's ID, so a token issued to one user doesn't unprotect for anyone else, and a
/// continuation is accepted only when the token unprotects for the signed-in user and hasn't expired. The check needs
/// no server-side state: Data Protection keys are shared through the database, so it holds across restarts and
/// replicas, where the previous in-memory ownership cache let any ID through on a cache miss.
/// </remarks>
public sealed class ChatConversationTokenService(IDataProtectionProvider dataProtectionProvider)
{
    internal const string Purpose = "EssentialCSharp.Web.Chat.ConversationToken.v1";

    /// <summary>How long a conversation can be continued after its latest response.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    public string Protect(string userId, string responseId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(responseId);
        return ProtectorFor(userId).Protect(responseId, Lifetime);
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
            payload = ProtectorFor(userId).Unprotect(token);
        }
        catch (CryptographicException)
        {
            // Tampered, expired, issued to another user or for another purpose, or not a token at all.
            return false;
        }

        if (payload.Length == 0)
        {
            return false;
        }

        responseId = payload;
        return true;
    }

    // Creating a protector is cheap; the user's ID as a sub-purpose derives a key no other user's token was made with.
    private ITimeLimitedDataProtector ProtectorFor(string userId) =>
        dataProtectionProvider.CreateProtector(Purpose, userId).ToTimeLimitedDataProtector();
}
