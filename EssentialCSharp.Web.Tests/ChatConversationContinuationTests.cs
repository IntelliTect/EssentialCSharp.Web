using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EssentialCSharp.Chat.Common.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using OpenAI.Responses;

namespace EssentialCSharp.Web.Tests;

/// <summary>
/// Regression tests: a chat conversation can be continued only by the user it belongs to, including on a different
/// server instance or after a restart. (The previous in-memory ownership check allowed any ID on a cache miss.)
/// </summary>
public class ChatConversationContinuationTests : IntegrationTestBase
{
    private const string HCaptchaTestToken = "10000000-aaaa-bbbb-cccc-000000000001";

    private WebApplicationFactory<Program> NewHost(RecordingChatService chat) =>
        Factory.Inner.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChatCompletionService>();
            services.AddSingleton<IChatCompletionService>(chat);
        }));

    private static async Task<(HttpStatusCode Status, string? Token)> SendAsync(WebApplicationFactory<Program> host, string userId, string? previousToken)
    {
        (string Name, string Value) cookie = await McpTestHelper.CreateIdentityApplicationCookieAsync(host.Services, userId);
        using HttpClient client = McpTestHelper.CreateClient(host);
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/chat/message")
        {
            Content = JsonContent.Create(new { message = "Hello", enableContextualSearch = false, captchaResponse = HCaptchaTestToken, previousResponseId = previousToken })
        };
        McpTestHelper.AddCookie(request, cookie.Name, cookie.Value);
        using HttpResponseMessage response = await client.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, body.RootElement.GetProperty("responseId").GetString());
    }

    [Test]
    public async Task AnotherUser_CannotContinueAConversation_EvenOnAFreshServerInstance()
    {
        RecordingChatService chat = new();
        await using WebApplicationFactory<Program> first = NewHost(chat);
        string userA = await McpTestHelper.CreateUserAsync(first.Services, "chat-owner-a");
        string userB = await McpTestHelper.CreateUserAsync(first.Services, "chat-owner-b");
        (_, string? tokenA) = await SendAsync(first, userA, previousToken: null);

        // A second instance (a restart or another replica) shares only the database.
        await using WebApplicationFactory<Program> second = NewHost(chat);
        int callsBefore = chat.PreviousResponseIds.Count;
        (HttpStatusCode byOtherUser, _) = await SendAsync(second, userB, tokenA);
        string?[] forwardedForOtherUser = [.. chat.PreviousResponseIds.Skip(callsBefore)];
        (HttpStatusCode byOwner, _) = await SendAsync(second, userA, tokenA);

        using (Assert.Multiple())
        {
            await Assert.That(tokenA).IsNotNull();
            await Assert.That(tokenA).DoesNotStartWith("resp_");
            await Assert.That(byOtherUser).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(forwardedForOtherUser).IsEmpty();
            await Assert.That(byOwner).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(chat.PreviousResponseIds.Last()).IsEqualTo(chat.IssuedResponseIds.First());
        }
    }

    [Test]
    public async Task ARawBackendResponseId_IsRejected()
    {
        RecordingChatService chat = new();
        await using WebApplicationFactory<Program> host = NewHost(chat);
        string user = await McpTestHelper.CreateUserAsync(host.Services, "chat-raw-id");

        (HttpStatusCode status, _) = await SendAsync(host, user, "resp_never_issued_to_this_user");

        using (Assert.Multiple())
        {
            await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(chat.PreviousResponseIds).IsEmpty();
        }
    }

    private sealed class RecordingChatService : IChatCompletionService
    {
        public ConcurrentQueue<string?> PreviousResponseIds { get; } = new();
        public ConcurrentQueue<string> IssuedResponseIds { get; } = new();
        public bool IsAvailable => true;
        public bool SupportsContextualSearch => true;

        public Task<(string response, string responseId)> GetChatCompletion(
            string prompt, string? systemPrompt = null, string? previousResponseId = null, McpClient? mcpClient = null,
#pragma warning disable OPENAI001 // Type is for evaluation purposes only and is subject to change or removal in future updates.
            IEnumerable<ResponseTool>? tools = null, ResponseReasoningEffortLevel? reasoningEffortLevel = null,
#pragma warning restore OPENAI001
            bool enableContextualSearch = false, string? endUserId = null, CancellationToken cancellationToken = default)
        {
            PreviousResponseIds.Enqueue(previousResponseId);
            string responseId = $"resp_{Guid.NewGuid():N}";
            IssuedResponseIds.Enqueue(responseId);
            return Task.FromResult(("reply", responseId));
        }

        public async IAsyncEnumerable<(string text, string? responseId)> GetChatCompletionStream(
            string prompt, string? systemPrompt = null, string? previousResponseId = null, McpClient? mcpClient = null,
#pragma warning disable OPENAI001 // Type is for evaluation purposes only and is subject to change or removal in future updates.
            IEnumerable<ResponseTool>? tools = null, ResponseReasoningEffortLevel? reasoningEffortLevel = null,
#pragma warning restore OPENAI001
            bool enableContextualSearch = false, string? endUserId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            PreviousResponseIds.Enqueue(previousResponseId);
            yield return ("reply", "resp_stream");
        }
    }
}
