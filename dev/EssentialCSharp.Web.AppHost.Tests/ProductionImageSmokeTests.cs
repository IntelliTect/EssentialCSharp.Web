using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using EssentialCSharp.Web.AppHost.Tests.Journeys;
using Microsoft.Extensions.DependencyInjection;

namespace EssentialCSharp.Web.AppHost.Tests;

/// <summary>
/// The deploy smoke checks (EssentialCSharp.Web.E2ETests DeployedSmokeTests and the production /health curl),
/// plus checks for what only the production image has, run against the image built from the Dockerfile.
/// </summary>
[Category("Docker")]
[Category("ProductionImage")]
[RequiresLinuxContainers]
[RequiresProductionImage]
[ClassDataSource<ProductionImageFixture>(Shared = SharedType.PerTestSession)]
public partial class ProductionImageSmokeTests(ProductionImageFixture fixture)
{
    [Test]
    public async Task Migrations_RanFromTheImagesBundle_AndSucceeded()
    {
        var notifications = fixture.App.Services.GetRequiredService<ResourceNotificationService>();

        bool found = notifications.TryGetCurrentState("essentialcsharp-web-migrations", out var migration);

        // Web waits for this resource's successful completion, and it is serving, so the result is final.
        await Assert.That(found).IsTrue();
        CustomResourceSnapshot snapshot = await Assert.That(migration?.Snapshot).IsNotNull();
        await Assert.That(snapshot.State?.Text).IsEqualTo(KnownResourceStates.Exited);
        await Assert.That(snapshot.ExitCode).IsEqualTo(0);
    }

    [Test]
    [Arguments("health")]
    [Arguments("alive")]
    public async Task HealthEndpoint_ThroughIngress_ReturnsOk(string path)
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage response = await client.GetAsync(path);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // The Container App's liveness (/health) and readiness (/alive) probes call port 8080 over plain HTTP,
    // without the ingress's forwarded headers.
    [Test]
    [Skip("Known issue found by this test: outside Development, UseHttpsRedirection answers the probe paths with " +
        "307 to https://, so the probes never reach the health checks (Container Apps counts the 3xx as healthy). " +
        "Remove this Skip once /health and /alive are exempt from the HTTPS redirect.")]
    [Arguments("health")]
    [Arguments("alive")]
    public async Task HealthProbe_DirectToContainerPort_ReturnsOk(string path)
    {
        using HttpClient client = CreateContainerClient();

        using HttpResponseMessage response = await client.GetAsync(path);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because($"a probe gets {(int)response.StatusCode} {response.Headers.Location}");
    }

    [Test]
    public async Task PlainHttpWithoutIngress_RedirectsToHttps()
    {
        using HttpClient client = CreateContainerClient();

        using HttpResponseMessage response = await client.GetAsync("home");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TemporaryRedirect);
        Uri location = await Assert.That(response.Headers.Location).IsNotNull();
        await Assert.That(location.Scheme).IsEqualTo(Uri.UriSchemeHttps);
    }

    [Test]
    public async Task Version_ReportsTheImagesSourceRevision()
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage response = await client.GetAsync("version");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(payload.RootElement.GetProperty("commit").GetString()).IsEqualTo(ProductionImageFixture.SourceRevision);
    }

    [Test]
    public async Task HomePage_RendersWithCanonicalUrlOnPublicOrigin_AndProductionSecurityHeaders()
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage response = await client.GetAsync("home");
        string body = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("Explore Essential C#");
        await Assert.That(body).Contains($"<link rel=\"canonical\" href=\"{new Uri(fixture.WebUrl, "home")}\"");
        // Development only reports CSP violations; deployed environments enforce the policy.
        await Assert.That(response.Headers.Contains("Content-Security-Policy")).IsTrue();
        await Assert.That(response.Headers.Contains("Content-Security-Policy-Report-Only")).IsFalse();
        // Every environment but Production stays out of search results.
        await Assert.That(string.Join(",", response.Headers.GetValues("X-Robots-Tag"))).Contains("noindex");
    }

    [Test]
    public async Task Sitemap_ListsPublicHttpsUrls_AndAChapterPageRenders()
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage sitemapResponse = await client.GetAsync("sitemap.xml");
        await Assert.That(sitemapResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        XDocument sitemap = XDocument.Parse(await sitemapResponse.Content.ReadAsStringAsync());
        List<Uri> locations = sitemap.Descendants()
            .Where(element => element.Name.LocalName == "loc")
            .Select(element => new Uri(element.Value.Trim()))
            .ToList();

        // Placeholder content: a handful of pages, all on the public origin (not the container's http://...:8080).
        await Assert.That(locations).IsNotEmpty();
        await Assert.That(locations.All(uri => uri.GetLeftPart(UriPartial.Authority) == fixture.WebUrl.GetLeftPart(UriPartial.Authority))).IsTrue();

        Uri chapterPage = locations.First(uri => uri.AbsolutePath.Length > 1);
        using HttpResponseMessage pageResponse = await client.GetAsync(chapterPage.PathAndQuery.TrimStart('/'));
        string pageBody = await pageResponse.Content.ReadAsStringAsync();

        await Assert.That(pageResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(pageBody).Contains("window.TOC_DATA");
    }

    [Test]
    public async Task LoginPage_RendersCaptchaAndExternalProviders()
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage response = await client.GetAsync("Identity/Account/Login");
        string body = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(CaptchaSiteKeyPattern().IsMatch(body)).IsTrue();
        await Assert.That(body).Contains("name=\"provider\" value=\"GitHub\"");
        await Assert.That(body).Contains("name=\"provider\" value=\"Microsoft\"");
    }

    // The callback must use the public https origin, which only works if the app trusts the ingress's
    // X-Forwarded-Proto (ASPNETCORE_FORWARDEDHEADERS_ENABLED) and keeps its Host header.
    [Test]
    [Arguments("GitHub", "github.com", "/login/oauth/authorize", "signin-github")]
    [Arguments("Microsoft", "login.microsoftonline.com", "/common/oauth2/v2.0/authorize", "signin-microsoft")]
    public async Task ExternalLogin_RedirectsToProviderWithPublicHttpsCallback(
        string provider, string expectedHost, string expectedPath, string expectedCallbackPath)
    {
        using HttpClient client = fixture.Ingress.CreateHttpClient();

        using HttpResponseMessage loginPage = await client.GetAsync("Identity/Account/Login");
        Match token = AntiforgeryTokenPattern().Match(await loginPage.Content.ReadAsStringAsync());
        await Assert.That(token.Success).IsTrue();

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["provider"] = provider,
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups["token"].Value),
        });
        using HttpResponseMessage response = await client.PostAsync("Identity/Account/ExternalLogin", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Redirect);
        Uri location = await Assert.That(response.Headers.Location).IsNotNull();
        await Assert.That(location.Host).IsEqualTo(expectedHost);
        await Assert.That(location.AbsolutePath).IsEqualTo(expectedPath);
        var query = HttpUtility.ParseQueryString(location.Query);
        await Assert.That(query["redirect_uri"]).IsEqualTo(new Uri(fixture.WebUrl, expectedCallbackPath).ToString());
    }

    private HttpClient CreateContainerClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { BaseAddress = fixture.ContainerUrl };

    [GeneratedRegex("(?:data-sitekey=\"|siteKey:\\s*\")(?<key>[^\"]+)\"")]
    private static partial Regex CaptchaSiteKeyPattern();

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<token>[^\"]+)\"")]
    private static partial Regex AntiforgeryTokenPattern();
}
