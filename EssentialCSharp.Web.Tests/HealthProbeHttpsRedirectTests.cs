using System.Net;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EssentialCSharp.Web.Tests;

/// <summary>
/// Outside Development the site redirects HTTP to HTTPS, but Azure Container Apps probes call the
/// container port over plain HTTP with no X-Forwarded-Proto. A failing health check must reach the
/// probe as a failure, not be masked by a redirect that the platform counts as healthy.
/// </summary>
public class HealthProbeHttpsRedirectTests : IntegrationTestBase
{
    [Test]
    [Arguments("/health")]
    [Arguments("/alive")]
    public async Task NonDevelopment_PlainHttpProbe_ReportsFailingHealthCheck(string path)
    {
        // Tagged "live" so it runs for /alive as well as /health.
        await using WebApplicationFactory<Program> factory = CreateStagingFactory(services =>
            services.AddHealthChecks().AddCheck("failing", () => HealthCheckResult.Unhealthy(), ["live"]));
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using HttpResponseMessage response = await client.GetAsync(path);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    [Test]
    public async Task NonDevelopment_PlainHttpPage_RedirectsToHttps()
    {
        await using WebApplicationFactory<Program> factory = CreateStagingFactory();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using HttpResponseMessage response = await client.GetAsync("/");

        await Assert.That((int)response.StatusCode).IsBetween(300, 399);
        Uri location = await Assert.That(response.Headers.Location).IsNotNull();
        await Assert.That(location.Scheme).IsEqualTo(Uri.UriSchemeHttps);
    }

    /// <summary>Configures the app like the Container App: Staging, with forwarded headers handled by the platform.</summary>
    private WebApplicationFactory<Program> CreateStagingFactory(Action<IServiceCollection>? configureServices = null) =>
        Factory.Inner.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Staging");
            builder.UseSetting("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true");

            // Staging loads no appsettings.Development.json, so supply the settings startup requires. Set all of
            // them here: CI has no user secrets, so a value that only a developer's secrets provide fails there.
            // None of these services is contacted: the factory swaps in SQLite, and the Key Vault
            // key encryptor is removed below.
            builder.UseSetting("ConnectionStrings:EssentialCSharpWebContextConnection", "Server=unused;Database=unused");
            builder.UseSetting("DataProtection:AzureKeyVaultKeyUri", "https://example.vault.azure.net/keys/test");
            builder.UseSetting("authentication:microsoft:clientid", "test");
            builder.UseSetting("authentication:microsoft:clientsecret", "test");
            builder.UseSetting("authentication:github:clientId", "test");
            builder.UseSetting("authentication:github:clientSecret", "test");
            builder.UseSetting("HCaptcha:AllowTestKeys", "true");
            builder.UseSetting("AuthMessageSender:APIKey", "test");
            builder.UseSetting("AuthMessageSender:SecretKey", "test");
            builder.UseSetting("AuthMessageSender:SendFromEmail", "no-reply@example.com");

            builder.ConfigureServices(services =>
            {
                services.PostConfigure<KeyManagementOptions>(options => options.XmlEncryptor = null);
                configureServices?.Invoke(services);
            });
        });
}
