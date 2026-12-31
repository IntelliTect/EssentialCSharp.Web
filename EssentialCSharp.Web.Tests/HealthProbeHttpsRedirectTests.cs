using System.Net;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EssentialCSharp.Web.Tests;

/// <summary>
/// Outside Development the site redirects HTTP to HTTPS, but Azure Container Apps probes call the
/// container port over plain HTTP with no X-Forwarded-Proto. The probe paths must reach the health
/// checks instead of getting a 307 that the platform would count as healthy.
/// </summary>
public class HealthProbeHttpsRedirectTests : IntegrationTestBase
{
    [Test]
    [Arguments("/health")]
    [Arguments("/alive")]
    public async Task NonDevelopment_PlainHttpProbe_ReachesHealthCheck(string path)
    {
        await using WebApplicationFactory<Program> factory = CreateStagingFactory();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using HttpResponseMessage response = await client.GetAsync(path);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("Healthy");
    }

    [Test]
    public async Task NonDevelopment_PlainHttpPage_StillRedirectsToHttps()
    {
        await using WebApplicationFactory<Program> factory = CreateStagingFactory();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using HttpResponseMessage response = await client.GetAsync("/healthz");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TemporaryRedirect);
        Uri location = await Assert.That(response.Headers.Location).IsNotNull();
        await Assert.That(location.Scheme).IsEqualTo(Uri.UriSchemeHttps);
    }

    /// <summary>Configures the app like the Container App: Staging, with forwarded headers handled by the platform.</summary>
    private WebApplicationFactory<Program> CreateStagingFactory() =>
        Factory.Inner.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Staging");
            builder.UseSetting("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true");

            // Staging loads no appsettings.Development.json, so supply the settings startup requires.
            // None of these services is contacted: the factory swaps in SQLite, and the Key Vault
            // key encryptor is removed below.
            builder.UseSetting("ConnectionStrings:EssentialCSharpWebContextConnection", "Server=unused;Database=unused");
            builder.UseSetting("DataProtection:AzureKeyVaultKeyUri", "https://example.vault.azure.net/keys/test");
            builder.UseSetting("authentication:microsoft:clientid", "test");
            builder.UseSetting("authentication:microsoft:clientsecret", "test");
            builder.UseSetting("authentication:github:clientId", "test");
            builder.UseSetting("authentication:github:clientSecret", "test");
            builder.UseSetting("HCaptcha:AllowTestKeys", "true");

            builder.ConfigureServices(services =>
                services.PostConfigure<KeyManagementOptions>(options => options.XmlEncryptor = null));
        });
}
