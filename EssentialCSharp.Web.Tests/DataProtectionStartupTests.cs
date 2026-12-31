using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;

namespace EssentialCSharp.Web.Tests;

/// <summary>When Data Protection keys may be stored without Key Vault encryption.</summary>
public class DataProtectionStartupTests
{
    [Test]
    [Arguments("Development", false)]
    [Arguments("Development", true)]
    [Arguments("Staging", true)]
    public async Task WithoutKeyVault_AllowedInDevelopmentOrWhenOptedInOutsideProduction(string environmentName, bool optedIn)
    {
        await Assert.That(() => Ensure(environmentName, optedIn)).ThrowsNothing();
    }

    [Test]
    [Arguments("Staging", false)]
    [Arguments("Production", false)]
    [Arguments("Production", true)]
    public async Task WithoutKeyVault_FailsStartupOtherwise(string environmentName, bool optedIn)
    {
        InvalidOperationException? failure = await Assert.That(() => Ensure(environmentName, optedIn)).Throws<InvalidOperationException>();

        await Assert.That(failure?.Message).Contains("DataProtection__AzureKeyVaultKeyUri");
    }

    private static void Ensure(string environmentName, bool optedIn)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [Program.AllowUnprotectedDataProtectionKeysKey] = optedIn ? "true" : "false",
            })
            .Build();

        Program.EnsureUnprotectedDataProtectionKeysAllowed(new HostingEnvironment { EnvironmentName = environmentName }, configuration);
    }
}
