using EssentialCSharp.Web.Services;
using Microsoft.AspNetCore.DataProtection;

namespace EssentialCSharp.Web.Tests;

public class ChatConversationTokenServiceTests
{
    private readonly ChatConversationTokenService _Service = new(new EphemeralDataProtectionProvider());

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
    public async Task ATokenFromADifferentKeyRing_IsRejected()
    {
        string token = new ChatConversationTokenService(new EphemeralDataProtectionProvider()).Protect("user-a", "resp_123");

        await Assert.That(_Service.TryGetResponseId("user-a", token, out _)).IsFalse();
    }
}
