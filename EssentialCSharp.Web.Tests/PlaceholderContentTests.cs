using System.Text.Json;
using System.Text.Json.Serialization;

namespace EssentialCSharp.Web.Tests;

/// <summary>
/// The placeholders in <c>EssentialCSharp.Web/Placeholders/</c> replace the private content package in builds without
/// feed access, which includes every pull request build. They must therefore deserialize into the model types the app
/// loads the real content with. Those models come from <c>EssentialCSharp.Shared.Models</c>, which is versioned with
/// the content package, so a package update that changes the content's shape fails here until the placeholders follow.
/// The options are stricter than the app's on purpose. They reject what the app would silently accept: a property the
/// model doesn't have (such as a renamed one), a missing required property, or a null the model doesn't allow.
/// </summary>
public class PlaceholderContentTests
{
    [Test]
    public async Task SitemapPlaceholder_DeserializesStrictlyIntoSiteMapping()
    {
        List<SiteMapping> entries = DeserializeStrictly<SiteMapping>("sitemap.json", new JsonSerializerOptions());

        await Assert.That(entries).IsNotEmpty();
        await Assert.That(entries.Where(entry => entry.Keys.Count == 0)).IsEmpty();
    }

    [Test]
    public async Task SitemapDescriptionsPlaceholder_DeserializesStrictlyIntoSiteMappingDescription()
    {
        List<SiteMappingDescription> entries = DeserializeStrictly<SiteMappingDescription>("sitemap.descriptions.json", new JsonSerializerOptions());

        await Assert.That(entries).IsNotEmpty();
        await Assert.That(entries.Where(entry => entry.Keys.Count == 0)).IsEmpty();
    }

    [Test]
    public async Task GuidelinesPlaceholder_DeserializesStrictlyIntoGuidelineListing()
    {
        List<GuidelineListing> entries = DeserializeStrictly<GuidelineListing>("guidelines.json", new JsonSerializerOptions(GuidelineListing.Options));

        await Assert.That(entries).IsNotEmpty();
    }

    private static List<T> DeserializeStrictly<T>(string placeholderName, JsonSerializerOptions options)
    {
        options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        options.RespectRequiredConstructorParameters = true;
        options.RespectNullableAnnotations = true;

        using FileStream stream = File.OpenRead(Path.Join(AppContext.BaseDirectory, "Placeholders", placeholderName));
        return JsonSerializer.Deserialize<List<T>>(stream, options)
            ?? throw new InvalidDataException($"Placeholders/{placeholderName} is empty");
    }
}
