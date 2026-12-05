using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.DataProtection;

namespace EssentialCSharp.Web.Tests;

public class ChatConversationTokenServiceTests
{
    private readonly EphemeralDataProtectionProvider _Provider = new();
    private readonly ChatConversationTokenService _Service;

    public ChatConversationTokenServiceTests() => _Service = new(_Provider);

    [Test]
    public async Task Token_ReturnsTheResponseIdToTheUserItWasIssuedTo()
    {
        string token = _Service.Protect("user-a", "resp_123");

        bool valid = _Service.TryGetResponseId("user-a", token, out string? responseId);

        using (Assert.Multiple())
        {
            await Assert.That(valid).IsTrue();
            await Assert.That(responseId).IsEqualTo("resp_123");
            await Assert.That(token).DoesNotContain("resp_123");
        }
    }

    [Test]
    public async Task Token_IsRejectedForAnotherUser()
    {
        string token = _Service.Protect("user-a", "resp_123");

        bool valid = _Service.TryGetResponseId("user-b", token, out string? responseId);

        using (Assert.Multiple())
        {
            await Assert.That(valid).IsFalse();
            await Assert.That(responseId).IsNull();
        }
    }

    [Test]
    [Arguments("resp_123")]
    [Arguments("not-a-token")]
    [Arguments("")]
    public async Task ARawResponseIdOrGarbage_IsRejected(string token)
    {
        await Assert.That(_Service.TryGetResponseId("user-a", token, out _)).IsFalse();
    }

    [Test]
    public async Task ATamperedToken_IsRejected()
    {
        string token = _Service.Protect("user-a", "resp_123");
        string tampered = token[..^2] + (token[^2] == 'A' ? "B" : "A") + token[^1];

        await Assert.That(_Service.TryGetResponseId("user-a", tampered, out _)).IsFalse();
    }

    [Test]
    public async Task AnExpiredToken_IsRejected()
    {
        // Same purpose and user as a real token, already past its expiry.
        string expired = _Provider.CreateProtector(ChatConversationTokenService.Purpose, "user-a")
            .ToTimeLimitedDataProtector()
            .Protect("resp_123", DateTimeOffset.UtcNow.AddMinutes(-1));

        await Assert.That(_Service.TryGetResponseId("user-a", expired, out _)).IsFalse();
    }

    [Test]
    public async Task ATokenInThePreviousUserInPayloadFormat_IsRejected()
    {
        string oldFormat = _Provider.CreateProtector(ChatConversationTokenService.Purpose)
            .ToTimeLimitedDataProtector()
            .Protect("user-a\nresp_123", ChatConversationTokenService.Lifetime);

        await Assert.That(_Service.TryGetResponseId("user-a", oldFormat, out _)).IsFalse();
    }

    [Test]
    public async Task ATokenWithAnEmptyResponseId_IsRejected()
    {
        string empty = _Provider.CreateProtector(ChatConversationTokenService.Purpose, "user-a")
            .ToTimeLimitedDataProtector()
            .Protect(string.Empty, ChatConversationTokenService.Lifetime);

        bool valid = _Service.TryGetResponseId("user-a", empty, out string? responseId);

        using (Assert.Multiple())
        {
            await Assert.That(valid).IsFalse();
            await Assert.That(responseId).IsNull();
        }
    }

    [Test]
    [Arguments("")]
    [Arguments(null)]
    public async Task AMissingUserId_IsRejected(string? userId)
    {
        string token = _Service.Protect("user-a", "resp_123");

        await Assert.That(_Service.TryGetResponseId(userId!, token, out _)).IsFalse();
    }

    [Test]
    public async Task ATokenFromADifferentKeyRing_IsRejected()
    {
        string token = new ChatConversationTokenService(new EphemeralDataProtectionProvider()).Protect("user-a", "resp_123");

        await Assert.That(_Service.TryGetResponseId("user-a", token, out _)).IsFalse();
    }
}
