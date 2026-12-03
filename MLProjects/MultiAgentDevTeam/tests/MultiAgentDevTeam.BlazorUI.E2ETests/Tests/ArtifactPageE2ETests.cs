using FluentAssertions;
using Microsoft.Playwright;
using MultiAgentDevTeam.Orchestrator.Services;
using Xunit;

namespace MultiAgentDevTeam.BlazorUI.E2ETests.Tests;

/// <summary>The artifacts/index.html page written into generated projects, opened from disk in Edge.</summary>
[Collection("Playwright")]
public sealed class ArtifactPageE2ETests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "artifact-page-" + Guid.NewGuid().ToString("N"));
    private IPlaywright _playwright = null!;
    private IBrowser _browser = null!;
    private IPage _page = null!;

    private static readonly ArtifactSection[] Sections =
    [
        new("Requirements", "requirements.md",
            "# Requirements\n\n| id | text |\n|---|---|\n| FR-1 | Print **Hello** |\n\n- one\n- two"),
        new("Source Code", "source-code.md",
            "### File: Program.cs\n```csharp\nConsole.WriteLine(\"<b>hi</b>\");\n```\n<img src=x onerror=alert(1)>"),
        new("Verification Report", "verification-report.md", "All requirements met.")
    ];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "index.html"), ArtifactPage.Build("Hello World in C#", Sections));
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = true });
        _page = await _browser.NewPageAsync();
        await _page.GotoAsync(new Uri(Path.Combine(_folder, "index.html")).AbsoluteUri);
    }

    public async Task DisposeAsync()
    {
        await _browser.DisposeAsync();
        _playwright.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private ILocator Section(string file) => _page.Locator($"details[data-file='{file}']");

    [Fact]
    public async Task ShowsOneCollapsedSectionPerArtifact()
    {
        var sections = _page.GetByTestId("artifact-section");

        (await sections.CountAsync()).Should().Be(3);
        (await sections.Locator("summary span").AllInnerTextsAsync())
            .Should().Equal("Requirements", "Source Code", "Verification Report");
        (await _page.GetByTestId("request").InnerTextAsync()).Should().Be("Hello World in C#");
        (await _page.Locator("details[open]").CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Expanding_RendersTheMdFile_AndCollapsingClosesIt()
    {
        var requirements = Section("requirements.md");
        var body = requirements.GetByTestId("artifact-body");

        await requirements.Locator("summary").ClickAsync();

        await body.Locator("h1").WaitForAsync();
        (await body.Locator("h1").InnerTextAsync()).Should().Be("Requirements");
        (await body.Locator("table td").AllInnerTextsAsync()).Should().Equal("FR-1", "Print Hello");
        (await body.Locator("td strong").InnerTextAsync()).Should().Be("Hello");
        (await body.Locator("li").CountAsync()).Should().Be(2);

        await requirements.Locator("summary").ClickAsync();

        // The browser fires "toggle" asynchronously, so wait for the section to be emptied
        await Assertions.Expect(requirements).Not.ToHaveAttributeAsync("open", "");
        await Assertions.Expect(body).ToBeEmptyAsync();
    }

    [Fact]
    public async Task ArtifactHtmlIsShownAsText_NeverRun()
    {
        var source = Section("source-code.md");

        await source.Locator("summary").ClickAsync();

        var code = source.Locator("pre code");
        await code.WaitForAsync();
        (await code.InnerTextAsync()).Should().Be("Console.WriteLine(\"<b>hi</b>\");");
        (await source.Locator(".body img").CountAsync()).Should().Be(0);
        (await source.Locator(".body b").CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ExpandAllAndCollapseAll_ToggleEverySection()
    {
        await _page.ClickAsync("#expand-all");
        await _page.Locator("details[open]").Nth(2).WaitForAsync();
        (await _page.Locator("details[open]").CountAsync()).Should().Be(3);

        await _page.ClickAsync("#collapse-all");
        await Assertions.Expect(_page.Locator("details[open]")).ToHaveCountAsync(0);
        await Assertions.Expect(_page.GetByTestId("artifact-body").First).ToBeEmptyAsync();
    }

    [Fact]
    public async Task EachSectionLinksToItsMdFile()
    {
        (await Section("verification-report.md").Locator("a.file").GetAttributeAsync("href"))
            .Should().Be("verification-report.md");
    }
}
