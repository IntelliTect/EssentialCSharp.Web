using EssentialCSharp.Web.E2ETests;
using Microsoft.Playwright;
using TUnit.Playwright;

namespace EssentialCSharp.Web.AppHost.Tests.Journeys;

[Category("Docker")]
[Category("Journey")]
[RequiresLinuxContainers]
[CaptureOnFailure]
[ClassDataSource<JourneyFixture>(Shared = SharedType.PerTestSession)]
[InheritsTests]
public class ReadingJourneyTests(JourneyFixture fixture) : ReadingJourneys(fixture);

/// <summary>The reading journey against the production image behind the HTTPS ingress.</summary>
[Category("Docker")]
[Category("Journey")]
[Category("ProductionImage")]
[RequiresLinuxContainers]
[RequiresProductionImage]
[CaptureOnFailure]
[ClassDataSource<ProductionImageFixture>(Shared = SharedType.PerTestSession)]
[InheritsTests]
public class ProductionImageReadingJourneyTests(ProductionImageFixture fixture) : ReadingJourneys(fixture);

public abstract class ReadingJourneys(JourneyFixture fixture) : PageTest
{
    // The production-image ingress uses a throwaway self-signed certificate.
    public override BrowserNewContextOptions ContextOptions(TestContext testContext)
    {
        BrowserNewContextOptions options = base.ContextOptions(testContext);
        options.IgnoreHTTPSErrors = fixture.WebUrl.Scheme == Uri.UriSchemeHttps;
        return options;
    }

    [Test]
    public async Task Reader_CanFilterContentsTurnPagesAndFollowSectionDeepLinks()
    {
        await Context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = "essential-csharp-consent",
                Value = "%7B%22analytics_storage%22%3A%22granted%22%2C%22_version%22%3A%223%22%7D",
                Url = fixture.WebUrl.GetLeftPart(UriPartial.Authority),
            },
        ]);

        ReadingJourneyResult journey = await ReadingJourney.RunAsync(Page, fixture.WebUrl);

        await Assert.That(journey.ChapterHref).IsEqualTo("introducing-c#overview");
        await Assert.That(journey.SectionHref).IsEqualTo("hello-world#hello-world");
        await Assert.That(journey.NextHref).IsEqualTo("c-syntax-fundamentals#c-syntax-fundamentals");
        await Assert.That(journey.PreviousHref).IsEqualTo("introducing-c#overview");
    }
}
