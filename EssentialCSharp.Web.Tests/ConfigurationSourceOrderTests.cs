using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;

namespace EssentialCSharp.Web.Tests;

/// <summary>
/// The app's configuration sources must keep the order WebApplication.CreateBuilder sets up:
/// appsettings.json, appsettings.{Environment}.json, user secrets (Development only), environment
/// variables, then command-line args. A later source wins.
/// </summary>
public class ConfigurationSourceOrderTests : IntegrationTestBase
{
    private const string UserSecretsFileName = "secrets.json";
    private const string BaseSettingsFileName = "appsettings.json";

    [Test]
    public async Task Development_UserSecrets_IsAConfigurationSource()
    {
        // Control for the non-Development test: proves the user-secrets provider can be found when present.
        IConfigurationRoot configuration = await CaptureConfigurationAsync("Development");

        await Assert.That(JsonFileProviders(configuration, UserSecretsFileName)).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments("Staging")]
    [Arguments("Production")]
    public async Task NonDevelopment_UserSecrets_IsNotAConfigurationSource(string environmentName)
    {
        IConfigurationRoot configuration = await CaptureConfigurationAsync(environmentName);

        await Assert.That(JsonFileProviders(configuration, UserSecretsFileName)).IsEmpty()
            .Because("a developer's user secrets must not leak into a non-Development run");
    }

    [Test]
    [Arguments("Development")]
    [Arguments("Staging")]
    [Arguments("Production")]
    public async Task Sources_AreLoadedOnceInFrameworkPriorityOrder(string environmentName)
    {
        IConfigurationRoot configuration = await CaptureConfigurationAsync(environmentName);
        List<IConfigurationProvider> providers = [.. configuration.Providers];

        List<JsonConfigurationProvider> baseFiles = JsonFileProviders(configuration, BaseSettingsFileName);
        await Assert.That(baseFiles).Count().IsEqualTo(1);
        int baseIndex = providers.IndexOf(baseFiles[0]);

        // appsettings.{Environment}.json is optional, so it is registered even when the file does not exist.
        List<JsonConfigurationProvider> environmentFiles =
            JsonFileProviders(configuration, $"appsettings.{environmentName}.json");
        await Assert.That(environmentFiles).Count().IsEqualTo(1);
        int environmentFileIndex = providers.IndexOf(environmentFiles[0]);
        await Assert.That(environmentFileIndex).IsGreaterThan(baseIndex);

        // The host also registers prefixed (ASPNETCORE_/DOTNET_) environment-variable and command-line
        // providers early for host settings; the last of each is the app-level one that must win.
        int environmentVariablesIndex = providers.FindLastIndex(p => p is EnvironmentVariablesConfigurationProvider);
        await Assert.That(environmentVariablesIndex).IsGreaterThan(environmentFileIndex);

        int commandLineIndex = providers.FindLastIndex(p => p is CommandLineConfigurationProvider);
        await Assert.That(commandLineIndex).IsGreaterThan(environmentVariablesIndex);
    }

    [Test]
    public async Task DevelopmentSettingsFile_OverridesAppSettingsJson()
    {
        // Both files set Logging:LogLevel:Default (Warning vs Information). Ask only the JSON file
        // providers, so environment variables on the test machine cannot change the result.
        IConfigurationRoot configuration = await CaptureConfigurationAsync("Development");
        const string key = "Logging:LogLevel:Default";

        string? baseValue = ValueFrom(JsonFileProviders(configuration, BaseSettingsFileName), key);
        string? developmentValue = ValueFrom(JsonFileProviders(configuration, "appsettings.Development.json"), key);
        await Assert.That(developmentValue).IsNotEqualTo(baseValue)
            .Because($"the test needs a key whose value differs between the two files; update {nameof(key)} if the files change");

        string? winner = ValueFrom(configuration.Providers.OfType<JsonConfigurationProvider>(), key);

        await Assert.That(winner).IsEqualTo(developmentValue);
    }

    [Test]
    [Arguments("Development")]
    [Arguments("Staging")]
    public async Task CommandLineSetting_OverridesAppSettingsJson(string environmentName)
    {
        // WebApplicationFactory passes UseSetting values to Main as --key=value command-line args.
        const string key = "SiteSettings:BaseUrl";
        const string commandLineValue = "https://command-line.example.test/";

        IConfigurationRoot configuration = await CaptureConfigurationAsync(
            environmentName, new Dictionary<string, string> { [key] = commandLineValue });

        await Assert.That(configuration[key]).IsEqualTo(commandLineValue);
    }

    private static List<JsonConfigurationProvider> JsonFileProviders(IConfigurationRoot configuration, string fileName) =>
        [.. configuration.Providers
            .OfType<JsonConfigurationProvider>()
            .Where(provider => string.Equals(provider.Source.Path, fileName, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Returns the value from the last (highest-priority) provider that has <paramref name="key"/>.</summary>
    private static string? ValueFrom(IEnumerable<IConfigurationProvider> providers, string key) =>
        providers.Reverse().Select(provider => provider.TryGet(key, out string? value) ? value : null)
            .FirstOrDefault(value => value is not null);

    /// <summary>
    /// Runs Program.Main up to host build in <paramref name="environmentName"/>, captures the finished
    /// configuration, then stops startup so no services start and no external resource is contacted.
    /// </summary>
    private async Task<IConfigurationRoot> CaptureConfigurationAsync(
        string environmentName, IReadOnlyDictionary<string, string>? settings = null)
    {
        IConfiguration? captured = null;
        await using WebApplicationFactory<Program> factory = Factory.Inner.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environmentName);
            // Main reads these before the host is built, and requires them outside Development.
            // Neither is contacted: startup stops below, before any service runs.
            builder.UseSetting("ConnectionStrings:EssentialCSharpWebContextConnection", "Server=unused;Database=unused");
            builder.UseSetting("DataProtection:AzureKeyVaultKeyUri", "https://example.vault.azure.net/keys/test");
            foreach ((string key, string value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices((context, _) =>
            {
                captured = context.Configuration;
                throw new ConfigurationCapturedException();
            });
        });

        // The host never finishes building, so reading Services always fails; the configuration is already captured.
        await Assert.That(() => factory.Services).Throws<Exception>();

        return captured switch
        {
            IConfigurationRoot root => root,
            null => throw new InvalidOperationException(
                "Main did not reach host build, so no configuration was captured; an earlier startup failure stopped it."),
            _ => throw new InvalidOperationException(
                $"Expected the host configuration to be an {nameof(IConfigurationRoot)}, got {captured.GetType()}."),
        };
    }

    private sealed class ConfigurationCapturedException() : Exception("Configuration captured; host startup stopped on purpose.");
}
