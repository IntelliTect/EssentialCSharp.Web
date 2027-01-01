using System.Collections.Concurrent;
using EssentialCSharp.Web.AppHost.Tests.Journeys;

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
WebApplication app = builder.Build();

var receivedPrompts = new ConcurrentQueue<string>();
FakeChatModelServer.MapCompletions(app, receivedPrompts);
FakeHCaptcha.MapSiteVerify(app);
// Lets tests assert what reached the model, as they do with the in-process fake's ReceivedPrompts.
app.MapGet("/received-prompts", () => Results.Json(receivedPrompts.ToArray()));

await app.RunAsync();
