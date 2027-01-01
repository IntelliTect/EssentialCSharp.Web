using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Aspire.Hosting.Testing;

namespace EssentialCSharp.Web.AppHost.Tests.Journeys;

/// <summary>
/// The standalone AppHost in production-image mode: Web runs from the image built by
/// <c>EssentialCSharp.Web/Dockerfile</c>, migrated by the image's <c>/app/efbundle</c>, configured with the
/// Container App's settings, and reached over HTTPS through <see cref="FakeContainerAppsIngress"/>.
/// </summary>
public sealed class ProductionImageFixture : JourneyFixture
{
    /// <summary>Passed as the image's SOURCE_REVISION build argument; <c>GET /version</c> must report it.</summary>
    public const string SourceRevision = "production-image-test";

    /// <summary>EssentialCSharp.Web.TestFakes: the fake model and hCaptcha as an Aspire project the container can reach.</summary>
    public const string FakesResource = "essentialcsharp-web-fakes";

    private FakeContainerAppsIngress? _ingress;

    public FakeContainerAppsIngress Ingress =>
        _ingress ?? throw new InvalidOperationException($"{nameof(ProductionImageFixture)} has not been initialized.");

    /// <summary>The ingress's HTTPS address, like the deployed site's URL.</summary>
    public override Uri WebUrl => Ingress.Url;

    /// <summary>The container's own plain-HTTP port, as the Container Apps health probes reach it.</summary>
    public Uri ContainerUrl => App.GetEndpoint(WebResource, "http");

    protected override string[] Args =>
    [
        .. base.Args,
        "--EssentialCSharpWeb:ProductionImage=true",
        $"--EssentialCSharpWeb:SourceRevision={SourceRevision}",
        // Aspire's container-to-host tunnel lets the container reach the fakes project on every engine; plain
        // host.docker.internal is the Podman VM, not the host, with Podman on Windows.
        "--ASPIRE_ENABLE_CONTAINER_TUNNEL=true",
    ];

    // A cold image build (npm, restore, publish and the EF bundle) takes several minutes.
    protected override TimeSpan ResourceTimeout => TimeSpan.FromMinutes(25);

    public override async Task InitializeAsync()
    {
        _ingress = await FakeContainerAppsIngress.StartAsync();
        var stopwatch = Stopwatch.StartNew();
        await base.InitializeAsync();
        Ingress.RouteTo(ContainerUrl);
        await WaitUntilServingAsync();
        Console.WriteLine($"Production image built, migrated and serving after {stopwatch.Elapsed:mm\\:ss}.");
    }

    // The in-process fakes aren't reachable from a container everywhere; ConfigureFakes runs them as a project.
    protected override Task StartFakesAsync() => Task.CompletedTask;

    protected override void ConfigureFakes(IDistributedApplicationTestingBuilder builder, IResourceBuilder<IResourceWithEnvironment> web)
    {
        var fakes = builder.AddDotnetProject(FakesResource, FindTestFakesProject(), options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        EndpointReference fakesEndpoint = fakes.GetEndpoint("http");
        web.WithEnvironment("AIOptions__LocalEndpoint", fakesEndpoint)
            .WithEnvironment("AIOptions__LocalChatModel", "fake-model")
            .WithEnvironment("HCaptcha__ApiBaseUrl", fakesEndpoint)
            // Canonical links, the sitemap and OAuth callbacks use the public HTTPS address, as SiteSettings__BaseUrl does in Azure.
            .WithEnvironment("SiteSettings__BaseUrl", Ingress.Url.ToString());
        if (web.Resource is IResourceWithWaitSupport waiter)
        {
            builder.CreateResourceBuilder(waiter).WaitFor(fakes);
        }
    }

    public override async Task<bool> ModelReceivedPromptAsync(string text)
    {
        using HttpClient client = App.CreateHttpClient(FakesResource, "http");
        string[] prompts = await client.GetFromJsonAsync<string[]>("received-prompts")
            ?? throw new InvalidOperationException($"{FakesResource} returned no prompt list.");
        return prompts.Any(prompt => prompt.Contains(text, StringComparison.Ordinal));
    }

    private static string FindTestFakesProject()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "dev", "EssentialCSharp.Web.TestFakes", "EssentialCSharp.Web.TestFakes.csproj");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate EssentialCSharp.Web.TestFakes.csproj above the test output.");
    }

    // A container reports Running before the app listens; readiness is the probe path answering through the ingress.
    private async Task WaitUntilServingAsync()
    {
        using HttpClient client = Ingress.CreateHttpClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        DateTime deadline = DateTime.UtcNow.AddMinutes(3);
        string lastResult = "no response";
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync("alive");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
                lastResult = $"HTTP {(int)response.StatusCode}";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastResult = ex.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new TimeoutException($"The production image did not answer /alive through the ingress within 3 minutes (last: {lastResult}).");
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_ingress is not null)
        {
            await _ingress.DisposeAsync();
        }
    }
}

/// <summary>
/// Production-image tests build the Web image (minutes when cold), so they run only when asked:
/// set ESSENTIALCSHARP_PRODUCTION_IMAGE_TESTS=true.
/// </summary>
public sealed class RequiresProductionImageAttribute()
    : SkipAttribute($"Set {VariableName}=true to build and test the production image.")
{
    public const string VariableName = "ESSENTIALCSHARP_PRODUCTION_IMAGE_TESTS";

    public override Task<bool> ShouldSkip(TestRegisteredContext context) =>
        Task.FromResult(!bool.TryParse(Environment.GetEnvironmentVariable(VariableName), out bool requested) || !requested);
}
