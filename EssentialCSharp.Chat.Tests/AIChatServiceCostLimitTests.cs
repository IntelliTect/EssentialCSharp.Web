using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using EssentialCSharp.Chat;
using EssentialCSharp.Chat.Common.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAI.Responses;

namespace EssentialCSharp.Chat.Tests;

/// <summary>
/// Regression tests: every chat request sent to the model provider caps its output, and a reply that stops at that
/// cap is delivered as a (shortened) reply rather than as a backend failure.
/// </summary>
public class AIChatServiceCostLimitTests
{
    [Test]
    public async Task GetChatCompletion_SendsTheConfiguredOutputCap_AndDoesNotTrimLongConversations()
    {
        CapturingHandler handler = new();
        AIChatService service = CreateService(handler, new AIOptions { ChatDeploymentName = "test-deployment", MaxOutputTokens = 1234 });

        await service.GetChatCompletion("hello", previousResponseId: "resp_previous");

        using JsonDocument body = JsonDocument.Parse(handler.LastRequestBody!);
        bool truncationSent = body.RootElement.TryGetProperty("truncation", out JsonElement truncation);
        using (Assert.Multiple())
        {
            await Assert.That(body.RootElement.GetProperty("max_output_tokens").GetInt32()).IsEqualTo(1234);
            // "auto" would silently drop the oldest turns and let a conversation grow forever at a full context
            // window per turn; the provider default ends it with a context-limit error instead.
            await Assert.That(truncationSent ? truncation.GetString() : "disabled").IsEqualTo("disabled");
        }
    }

    [Test]
    public async Task GetChatCompletion_UsesADefaultOutputCapWhenNoneIsConfigured()
    {
        CapturingHandler handler = new();
        AIChatService service = CreateService(handler, new AIOptions { ChatDeploymentName = "test-deployment" });

        await service.GetChatCompletion("hello");

        using JsonDocument body = JsonDocument.Parse(handler.LastRequestBody!);
        await Assert.That(body.RootElement.GetProperty("max_output_tokens").GetInt32()).IsEqualTo(AIOptions.DefaultMaxOutputTokens);
    }

    [Test]
    public async Task GetChatCompletionStream_ThatStopsAtTheOutputCap_EndsNormallyWithANotice()
    {
        CapturingHandler handler = new() { StreamBody = IncompleteStream("max_output_tokens") };
        AIChatService service = CreateService(handler, new AIOptions { ChatDeploymentName = "test-deployment", MaxOutputTokens = 50 });

        List<(string Text, string? ResponseId)> updates = [];
        await foreach ((string text, string? responseId) in service.GetChatCompletionStream("hello"))
        {
            updates.Add((text, responseId));
        }

        string reply = string.Concat(updates.Select(u => u.Text));
        using (Assert.Multiple())
        {
            await Assert.That(reply).StartsWith("partial answer", StringComparison.Ordinal);
            await Assert.That(reply).EndsWith(AIChatService.MaxOutputTokensNotice, StringComparison.Ordinal);
            await Assert.That(updates.Select(u => u.ResponseId)).Contains("resp_stream");
        }
    }

    [Test]
    public async Task GetChatCompletionStream_IncompleteForAnotherReason_IsStillAFailure()
    {
        CapturingHandler handler = new() { StreamBody = IncompleteStream("some_other_reason") };
        AIChatService service = CreateService(handler, new AIOptions { ChatDeploymentName = "test-deployment" });

        await Assert.ThrowsAsync<ChatBackendUnavailableException>(async () =>
        {
            await foreach (var _ in service.GetChatCompletionStream("hello"))
            {
            }
        });
    }

    private static string IncompleteStream(string reason) =>
        Event("response.created", """{"type":"response.created","sequence_number":0,"response":{"id":"resp_stream","object":"response","created_at":0,"status":"in_progress","model":"test-deployment","output":[]}}""")
        + Event("response.output_text.delta", """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"partial answer","logprobs":[]}""")
        + Event("response.incomplete", $$$"""{"type":"response.incomplete","sequence_number":2,"response":{"id":"resp_stream","object":"response","created_at":0,"status":"incomplete","incomplete_details":{"reason":"{{{reason}}}"},"model":"test-deployment","output":[]}}""");

    private static string Event(string name, string data) => $"event: {name}\ndata: {data}\n\n";

    private static AIChatService CreateService(CapturingHandler handler, AIOptions aiOptions)
    {
#pragma warning disable OPENAI001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
        ResponsesClientOptions options = new()
        {
            Endpoint = new Uri("http://localhost/openai/deployments/test-deployment"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
        };
        ResponsesClient responseClient = new(new ApiKeyCredential("test-key"), options);
#pragma warning restore OPENAI001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

        return new AIChatService(Options.Create(aiOptions), searchService: null!, responseClient, NullLogger<AIChatService>.Instance);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private const string CompletedResponse =
            """{"id":"resp_new","object":"response","created_at":0,"status":"completed","model":"test-deployment","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"hi","annotations":[]}]}]}""";

        public string? LastRequestBody { get; private set; }

        /// <summary>When set, streaming requests get this server-sent-events body.</summary>
        public string? StreamBody { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return StreamBody is null
                ? CreateResponse(CompletedResponse, "application/json")
                : CreateResponse(StreamBody, "text/event-stream");
        }

        // The response goes to the HttpClient pipeline, which disposes it.
        private static HttpResponseMessage CreateResponse(string content, string mediaType)
        {
            HttpResponseMessage response = new(HttpStatusCode.OK);
            response.Content = new StringContent(content, Encoding.UTF8, mediaType);
            return response;
        }
    }
}
