using EssentialCSharp.Web.Services;
using EssentialCSharp.Web.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace EssentialCSharp.Web.Tests;

public class BookContentToolTests
{
    [Test]
    public async Task GetSectionContent_AllowsDotDotPrefixDirectoryName()
    {
        string contentRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string chapterDirectory = Path.Combine(contentRoot, "..notes");
        Directory.CreateDirectory(chapterDirectory);

        string chapterPath = Path.Combine(chapterDirectory, "01.html");
        await File.WriteAllTextAsync(
            chapterPath,
            """
            <div>
              <div id="sample-anchor" class="section-heading">Sample Heading</div>
              <p>This is test content.</p>
            </div>
            """);

        try
        {
            BookContentTool sut = CreateSut(
                contentRoot,
                new SiteMapping(
                    keys: ["sample-section"],
                    primaryKey: "sample-section",
                    pagePath: ["..notes", "01.html"],
                    chapterNumber: 1,
                    pageNumber: 1,
                    orderOnPage: 1,
                    chapterTitle: "Sample Chapter",
                    rawHeading: "Sample Heading",
                    anchorId: "sample-anchor",
                    indentLevel: 0));

            string result = await sut.GetSectionContent("sample-section");

            await Assert.That(result).Contains("This is test content.");
        }
        finally
        {
            Directory.Delete(contentRoot, recursive: true);
        }
    }

    [Test]
    public async Task GetSectionContent_RejectsPathTraversal()
    {
        string contentRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(contentRoot);

        try
        {
            BookContentTool sut = CreateSut(
                contentRoot,
                new SiteMapping(
                    keys: ["bad-section"],
                    primaryKey: "bad-section",
                    pagePath: ["..", "outside.html"],
                    chapterNumber: 1,
                    pageNumber: 1,
                    orderOnPage: 1,
                    chapterTitle: "Sample Chapter",
                    rawHeading: "Sample Heading",
                    anchorId: "sample-anchor",
                    indentLevel: 0));

            string result = await sut.GetSectionContent("bad-section");

            await Assert.That(result).IsEqualTo("Section 'bad-section' has an invalid path.");
        }
        finally
        {
            Directory.Delete(contentRoot, recursive: true);
        }
    }

    private static BookContentTool CreateSut(string contentRootPath, SiteMapping siteMapping)
    {
        Mock<ISiteMappingService> siteMappingService = new();
        siteMappingService.SetupGet(s => s.SiteMappings).Returns([siteMapping]);

        Mock<IBookToolQueryService> bookToolQueryService = new();
        Mock<IListingSourceCodeService> listingSourceCodeService = new();
        Mock<IWebHostEnvironment> environment = new();
        environment.SetupGet(e => e.ContentRootPath).Returns(contentRootPath);

        ServiceProvider serviceProvider = new ServiceCollection().BuildServiceProvider();

        return new BookContentTool(
            siteMappingService.Object,
            bookToolQueryService.Object,
            listingSourceCodeService.Object,
            environment.Object,
            serviceProvider);
    }
}
