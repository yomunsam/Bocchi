using System.Net;
using System.Text.Json;
using System.Xml.Linq;

using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Exceptions;
using Bocchi.Generator.Pipeline;
using Bocchi.Generator.Sinks;
using Bocchi.Workspace.Scanning;

using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.Generator.Tests;

public sealed class GeneratorSeoOutputTests
{
    [Fact]
    public async Task Atom_UsesStableLanguageSpecificIdsAndAbsoluteBodyUrls()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var fixture = new TestWorkspaceFixture();
        await SeedMultilingualContentAsync(fixture);
        var siteFile = fixture.Layout.Workspace.SiteSettingsFile;
        var siteYaml = await File.ReadAllTextAsync(siteFile, cancellationToken);
        await File.WriteAllTextAsync(siteFile, siteYaml.Replace("https://bocchi.example/", "https://bocchi.example/blog/", StringComparison.Ordinal), cancellationToken);
        var postDir = Path.Combine(fixture.Layout.Workspace.PostsDirectory, "2025", "hello");
        await File.WriteAllTextAsync(Path.Combine(postDir, "index.en-US.md"), """
            ---
            title: Hello in English
            slug: hello
            status: Published
            language: en-US
            publishedAt: 2025-03-14T08:00:00Z
            ---
            ![Alt](assets/c.jpg)

            [About](/about/?a=1&b=2)

            <img data-src="/keep.png" src='//cdn.example/picture.png' alt="href='/keep-me/'">

            <picture><source srcset="/media/one.webp 480w, /media/two.webp 960w, data:image/webp;base64,AA== 1200w"><img src="/media/base.png"></picture>

            Relative [link](local.html).
            """, cancellationToken);
        File.Delete(Path.Combine(postDir, "index.zh-TW.md"));
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();
        var result = await pipeline.RunAsync(new BuildOptions(), new FileSystemBuildSink(fixture.Layout), null, "0.0.0-test", cancellationToken);

        result.Status.Should().Be(BuildStatus.Succeeded);
        var feed = XDocument.Load(Path.Combine(fixture.Layout.PublicOutputDirectory, "feed.xml"));
        XNamespace atom = "http://www.w3.org/2005/Atom";
        ((string?)feed.Root!.Attribute(XNamespace.Xml + "base")).Should().Be("https://bocchi.example/blog/");
        var entries = feed.Root.Elements(atom + "entry").ToDictionary(entry => (string)entry.Attribute(XNamespace.Xml + "lang")!);
        entries.Keys.Should().BeEquivalentTo("zh-CN", "en-US");
        var expectedId = "tag:bocchi.example,2025-03-14:posts/2025/hello";
        entries["zh-CN"].Element(atom + "id")!.Value.Should().Be(expectedId);
        entries["en-US"].Element(atom + "id")!.Value.Should().Be(expectedId + "@en-US");
        foreach (var entry in entries.Values)
        {
            entry.Element(atom + "content")!.Value
                .Should().Contain("src=\"https://bocchi.example/blog/media/posts/2025/hello/c.jpg\"");
        }

        var body = entries["en-US"].Element(atom + "content")!.Value;
        body.Should().Contain("href=\"https://bocchi.example/blog/about/?a=1&amp;b=2\"")
            .And.Contain("src='//cdn.example/picture.png'")
            .And.Contain("data-src=\"/keep.png\"")
            .And.Contain("alt=\"href='/keep-me/'\"")
            .And.Contain("srcset=\"https://bocchi.example/blog/media/one.webp 480w, https://bocchi.example/blog/media/two.webp 960w, data:image/webp;base64,AA== 1200w\"")
            .And.Contain("src=\"https://bocchi.example/blog/media/base.png\"")
            .And.Contain("href=\"local.html\"");
        var posts = await ReadThemeInputArrayAsync(fixture, "posts.json");
        posts.Single(item => item.GetProperty("language").GetString() == "en-US").GetProperty("html").GetString()
            .Should().Contain("src=\"/media/posts/2025/hello/c.jpg\"");
    }

    [Fact]
    public async Task Sitemap_TracksVariantSourceTimesAndRebuildsWhenOnlyMtimeChanges()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var fixture = new TestWorkspaceFixture();
        await SeedMultilingualContentAsync(fixture);
        var workspace = fixture.Layout.Workspace;
        var pageDir = Path.Combine(workspace.PagesDirectory, "about");
        var workDir = Path.Combine(workspace.WorksDirectory, "2026", "portfolio");
        var translation = Path.Combine(pageDir, "index.zh-TW.md");
        var firstDate = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(pageDir, "index.md"), firstDate);
        File.SetLastWriteTimeUtc(translation, firstDate.AddDays(1));
        File.SetLastWriteTimeUtc(Path.Combine(workDir, "index.md"), firstDate.AddDays(2));
        File.SetLastWriteTimeUtc(Path.Combine(workDir, "index.zh-TW.md"), firstDate.AddDays(3));
        File.SetLastWriteTimeUtc(Path.Combine(workspace.PostsDirectory, "2025", "hello", "index.md"), firstDate.AddDays(4));
        File.SetLastWriteTimeUtc(Path.Combine(workspace.NotesDirectory, "2025", "0314", "1230-k7p9xq2m", "index.md"), firstDate.AddDays(5));
        var options = new BuildOptions
        {
            Localization = CreateLocalizationOptions(),
            WorkCategories =
            [
                new BuildCategoryNode { Id = "web", Name = "Web", Slug = "web" },
            ],
        };
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();
        var sink = new FileSystemBuildSink(fixture.Layout);
        var first = await pipeline.RunAsync(options, sink, null, "0.0.0-test", cancellationToken);

        first.Status.Should().Be(BuildStatus.Succeeded);
        var sitemapPath = Path.Combine(fixture.Layout.PublicOutputDirectory, "sitemap.xml");
        var entries = ReadSitemap(sitemapPath);
        foreach (var path in new[] { "posts/", "works/", "notes/", "friends/", "works/categories/web/" })
        {
            entries.Keys.Should().Contain(path);
        }

        entries["about/"].Should().Be("2024-01-02T03:04:05Z");
        entries["zh-TW/about/"].Should().Be("2024-01-03T03:04:05Z");
        entries["works/2026/portfolio/"].Should().Be("2024-01-04T03:04:05Z");
        entries["zh-TW/works/2026/portfolio/"].Should().Be("2024-01-05T03:04:05Z");
        entries["posts/2025/hello/"].Should().Be("2024-01-06T03:04:05Z");
        entries["notes/k7p9xq2m/"].Should().Be("2024-01-07T03:04:05Z");
        entries["zh-TW/posts/2025/hello/"].Should().Be("2026-01-01T18:20:00Z");

        File.SetLastWriteTimeUtc(translation, firstDate.AddDays(6));
        var second = await pipeline.RunAsync(options, sink, null, "0.0.0-test", cancellationToken);
        second.Status.Should().Be(BuildStatus.Succeeded);
        second.Fingerprint!.Value.Should().NotBe(first.Fingerprint!.Value);
        entries["zh-TW/about/"] = "2024-01-08T03:04:05Z";
        ReadSitemap(sitemapPath).Should().BeEquivalentTo(entries);

        var third = await pipeline.RunAsync(options, sink, null, "0.0.0-test", cancellationToken);
        third.Status.Should().Be(BuildStatus.Skipped);
        third.Fingerprint!.Value.Should().Be(second.Fingerprint.Value);
    }

    [Theory]
    [InlineData("en-us", "en-US")]
    [InlineData("Feed.XML", null)]
    [InlineData("search", null)]
    [InlineData("404", null)]
    [InlineData("about", "posts")]
    public async Task ContentGraph_RejectsReservedRoutesAndLanguagePrefixes(string slug, string? language)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var fixture = new TestWorkspaceFixture();
        var page = Path.Combine(fixture.Layout.Workspace.PagesDirectory, "about", "index.md");
        await File.WriteAllTextAsync(page, $"---\ntitle: About\nslug: {slug}\nstatus: Published\n---\nBody.\n", cancellationToken);
        var scan = await fixture.Services.GetRequiredService<ContentScanner>().ScanAsync(cancellationToken);
        scan.Errors.Should().BeEmpty();
        var builder = fixture.Services.GetRequiredService<ContentGraphBuilder>();
        var build = () => builder.Build(scan, new ContentGraphOptions
        {
            FriendsDirectoryAbsolute = fixture.Layout.Workspace.FriendsDirectory,
            EnabledLanguages = language is null ? [] : [language],
        });

        build.Should().Throw<ContentGraphException>().WithMessage("*冲突*");
    }

    [Fact]
    public async Task ThemeInput_ExposesMultilingualSeoFieldsForPostPageAndWorkVariants()
    {
        using var fixture = new TestWorkspaceFixture();
        await SeedMultilingualContentAsync(fixture);
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();

        var result = await pipeline.RunAsync(
            new BuildOptions { Mode = BuildMode.FullBuild, Localization = CreateLocalizationOptions() },
            new FileSystemBuildSink(fixture.Layout),
            themeId: null,
            bocchiVersion: "0.0.0-test",
            cancellationToken: default);

        result.Status.Should().Be(BuildStatus.Succeeded);

        var posts = await ReadThemeInputArrayAsync(fixture, "posts.json");
        var zhCnPost = posts.Single(item => item.GetProperty("id").GetString() == "posts/2025/hello@zh-CN");
        zhCnPost.GetProperty("language").GetString().Should().Be("zh-CN");
        zhCnPost.GetProperty("siteRelativeUrl").GetString().Should().Be("/posts/2025/hello/");
        zhCnPost.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/posts/2025/hello/");
        var zhCnPostAlternate = zhCnPost.GetProperty("localization").GetProperty("alternates").EnumerateArray()
            .Single(alternate => alternate.GetProperty("language").GetString() == "zh-TW");
        zhCnPostAlternate.GetProperty("hreflang").GetString().Should().Be("zh-TW");
        zhCnPostAlternate.GetProperty("siteRelativeUrl").GetString().Should().Be("/zh-TW/posts/2025/hello/");
        zhCnPostAlternate.GetProperty("href").GetString().Should().Be("https://bocchi.example/zh-TW/posts/2025/hello/");

        var zhTwPost = posts.Single(item => item.GetProperty("id").GetString() == "posts/2025/hello@zh-TW");
        zhTwPost.GetProperty("language").GetString().Should().Be("zh-TW");
        zhTwPost.GetProperty("siteRelativeUrl").GetString().Should().Be("/zh-TW/posts/2025/hello/");
        zhTwPost.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/zh-TW/posts/2025/hello/");
        var postAlternate = zhTwPost.GetProperty("localization").GetProperty("alternates").EnumerateArray()
            .Single(alternate => alternate.GetProperty("language").GetString() == "zh-CN");
        postAlternate.GetProperty("hreflang").GetString().Should().Be("zh-CN");
        postAlternate.GetProperty("siteRelativeUrl").GetString().Should().Be("/posts/2025/hello/");
        postAlternate.GetProperty("href").GetString().Should().Be("https://bocchi.example/posts/2025/hello/");

        var pages = await ReadThemeInputArrayAsync(fixture, "pages.json");
        var zhCnPage = pages.Single(item => item.GetProperty("id").GetString() == "pages/about@zh-CN");
        zhCnPage.GetProperty("language").GetString().Should().Be("zh-CN");
        zhCnPage.GetProperty("siteRelativeUrl").GetString().Should().Be("/about/");
        zhCnPage.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/about/");
        zhCnPage.GetProperty("localization").GetProperty("alternates").EnumerateArray().Should().Contain(alternate =>
            alternate.GetProperty("hreflang").GetString() == "zh-TW" &&
            alternate.GetProperty("siteRelativeUrl").GetString() == "/zh-TW/about/" &&
            alternate.GetProperty("href").GetString() == "https://bocchi.example/zh-TW/about/");
        var zhTwPage = pages.Single(item => item.GetProperty("id").GetString() == "pages/about@zh-TW");
        zhTwPage.GetProperty("language").GetString().Should().Be("zh-TW");
        zhTwPage.GetProperty("siteRelativeUrl").GetString().Should().Be("/zh-TW/about/");
        zhTwPage.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/zh-TW/about/");
        zhTwPage.GetProperty("localization").GetProperty("alternates").EnumerateArray().Should().Contain(alternate =>
            alternate.GetProperty("hreflang").GetString() == "zh-CN" &&
            alternate.GetProperty("siteRelativeUrl").GetString() == "/about/" &&
            alternate.GetProperty("href").GetString() == "https://bocchi.example/about/");

        var works = await ReadThemeInputArrayAsync(fixture, "works.json");
        var zhCnWork = works.Single(item => item.GetProperty("id").GetString() == "works/2026/portfolio@zh-CN");
        zhCnWork.GetProperty("language").GetString().Should().Be("zh-CN");
        zhCnWork.GetProperty("siteRelativeUrl").GetString().Should().Be("/works/2026/portfolio/");
        zhCnWork.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/works/2026/portfolio/");
        zhCnWork.GetProperty("localization").GetProperty("alternates").EnumerateArray().Should().Contain(alternate =>
            alternate.GetProperty("hreflang").GetString() == "zh-TW" &&
            alternate.GetProperty("siteRelativeUrl").GetString() == "/zh-TW/works/2026/portfolio/" &&
            alternate.GetProperty("href").GetString() == "https://bocchi.example/zh-TW/works/2026/portfolio/");
        var zhTwWork = works.Single(item => item.GetProperty("id").GetString() == "works/2026/portfolio@zh-TW");
        zhTwWork.GetProperty("language").GetString().Should().Be("zh-TW");
        zhTwWork.GetProperty("siteRelativeUrl").GetString().Should().Be("/zh-TW/works/2026/portfolio/");
        zhTwWork.GetProperty("canonicalUrl").GetString().Should().Be("https://bocchi.example/zh-TW/works/2026/portfolio/");
        zhTwWork.GetProperty("localization").GetProperty("sourceLanguage").GetString().Should().Be("zh-CN");
        zhTwWork.GetProperty("localization").GetProperty("sourceContentId").GetString().Should().Be("works/2026/portfolio@zh-CN");

        var navigation = await ReadNavigationItemsAsync(fixture);
        var aboutNavigation = navigation.Single();
        aboutNavigation.GetProperty("href").GetString().Should().Be("/about/");
        aboutNavigation.GetProperty("languageHrefs").GetProperty("zh-CN").GetString().Should().Be("/about/");
        aboutNavigation.GetProperty("languageHrefs").GetProperty("zh-TW").GetString().Should().Be("/zh-TW/about/");
    }

    [Fact]
    public async Task SitemapAndBocchiMonoTheme_RenderMultilingualSeoLinks()
    {
        using var fixture = new TestWorkspaceFixture();
        await SeedMultilingualContentAsync(fixture);
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();

        var result = await pipeline.RunAsync(
            new BuildOptions { Mode = BuildMode.FullBuild, Localization = CreateLocalizationOptions() },
            new FileSystemBuildSink(fixture.Layout),
            themeId: null,
            bocchiVersion: "0.0.0-test",
            cancellationToken: default);

        result.Status.Should().Be(BuildStatus.Succeeded);

        var sitemap = XDocument.Load(Path.Combine(fixture.Layout.PublicOutputDirectory, "sitemap.xml"));
        XNamespace sm = "http://www.sitemaps.org/schemas/sitemap/0.9";
        XNamespace xhtml = "http://www.w3.org/1999/xhtml";
        var locs = sitemap.Root!.Elements(sm + "url").Select(url => url.Element(sm + "loc")?.Value).ToArray();
        locs.Should().Contain("https://bocchi.example/posts/2025/hello/");
        locs.Should().Contain("https://bocchi.example/zh-TW/posts/2025/hello/");
        locs.Should().Contain("https://bocchi.example/about/");
        locs.Should().Contain("https://bocchi.example/zh-TW/about/");
        locs.Should().Contain("https://bocchi.example/works/2026/portfolio/");
        locs.Should().Contain("https://bocchi.example/zh-TW/works/2026/portfolio/");
        var zhTwPost = sitemap.Root.Elements(sm + "url")
            .Single(url => url.Element(sm + "loc")?.Value == "https://bocchi.example/zh-TW/posts/2025/hello/");
        zhTwPost.Elements(xhtml + "link").Should().Contain(link =>
            (string?)link.Attribute("rel") == "alternate" &&
            (string?)link.Attribute("hreflang") == "zh-CN" &&
            (string?)link.Attribute("href") == "https://bocchi.example/posts/2025/hello/");
        zhTwPost.Elements(xhtml + "link").Should().Contain(link =>
            (string?)link.Attribute("hreflang") == "zh-TW" &&
            (string?)link.Attribute("href") == "https://bocchi.example/zh-TW/posts/2025/hello/");
        var zhTwPage = sitemap.Root.Elements(sm + "url")
            .Single(url => url.Element(sm + "loc")?.Value == "https://bocchi.example/zh-TW/about/");
        zhTwPage.Elements(xhtml + "link").Should().Contain(link =>
            (string?)link.Attribute("hreflang") == "zh-CN" &&
            (string?)link.Attribute("href") == "https://bocchi.example/about/");
        var zhTwWork = sitemap.Root.Elements(sm + "url")
            .Single(url => url.Element(sm + "loc")?.Value == "https://bocchi.example/zh-TW/works/2026/portfolio/");
        zhTwWork.Elements(xhtml + "link").Should().Contain(link =>
            (string?)link.Attribute("hreflang") == "zh-CN" &&
            (string?)link.Attribute("href") == "https://bocchi.example/works/2026/portfolio/");

        var html = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "posts",
            "2025",
            "hello",
            "index.html"));
        html.Should().Contain("""<html lang="zh-TW">""");
        html.Should().Contain("""<link rel="canonical" href="https://bocchi.example/zh-TW/posts/2025/hello/">""");
        html.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://bocchi.example/posts/2025/hello/">""");
        html.Should().Contain("""<link rel="alternate" hreflang="zh-TW" href="https://bocchi.example/zh-TW/posts/2025/hello/">""");

        var pageHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "about",
            "index.html"));
        pageHtml.Should().Contain("""<html lang="zh-TW">""");
        pageHtml.Should().Contain("""<link rel="canonical" href="https://bocchi.example/zh-TW/about/">""");
        pageHtml.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://bocchi.example/about/">""");

        var workHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "works",
            "2026",
            "portfolio",
            "index.html"));
        workHtml.Should().Contain("""<html lang="zh-TW">""");
        workHtml.Should().Contain("""<link rel="canonical" href="https://bocchi.example/zh-TW/works/2026/portfolio/">""");
        workHtml.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://bocchi.example/works/2026/portfolio/">""");
    }

    [Fact]
    public async Task BocchiMonoTheme_RendersPageLanguageContextAndTranslationNotice()
    {
        using var fixture = new TestWorkspaceFixture();
        await SeedMultilingualContentAsync(fixture);
        await SeedSingleLanguagePageAsync(fixture);
        var pipeline = fixture.Services.GetRequiredService<GeneratorPipeline>();

        var result = await pipeline.RunAsync(
            new BuildOptions { Mode = BuildMode.FullBuild, Localization = CreateLocalizationOptions() },
            new FileSystemBuildSink(fixture.Layout),
            themeId: null,
            bocchiVersion: "0.0.0-test",
            cancellationToken: default);

        result.Status.Should().Be(BuildStatus.Succeeded);

        var zhTwPostHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "posts",
            "2025",
            "hello",
            "index.html"));
        zhTwPostHtml.Should().Contain("""data-bocchi-page-hrefs=""");
        zhTwPostHtml.Should().NotContain("""data-bocchi-language-switch""");
        zhTwPostHtml.Should().Contain("""data-bocchi-article-time""");
        zhTwPostHtml.Should().Contain("data-bocchi-i18n=\"content.time.updatedAt\"");
        zhTwPostHtml.Should().NotContain("ASIA/SHANGHAI");
        var zhTwPostText = WebUtility.HtmlDecode(zhTwPostHtml);
        zhTwPostText.Should().Contain("简体中文");
        zhTwPostText.Should().Contain("修改於");
        zhTwPostText.Should().Contain("2026-01-02 02:20");
        zhTwPostText.Should().Contain("UTC+8");
        zhTwPostHtml.Should().Contain("""data-bocchi-translation-notice""");
        zhTwPostText.Should().Contain("""data-bocchi-i18n="content.translationNotice">此頁面為翻譯版本。""");
        zhTwPostText.Should().Contain("""data-bocchi-i18n="content.viewOriginal">查看原文""");
        zhTwPostHtml.Should().Contain("data-bocchi-language-link=\"zh-CN\"");
        zhTwPostHtml.Should().Contain("href=\"../../../../posts/2025/hello/\"");

        var zhTwPageHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "about",
            "index.html"));
        zhTwPageHtml.Should().Contain("""data-bocchi-page-hrefs=""");
        zhTwPageHtml.Should().NotContain("""data-bocchi-language-switch""");
        zhTwPageHtml.Should().Contain("""data-bocchi-translation-notice""");
        zhTwPageHtml.Should().Contain("data-bocchi-language-link=\"zh-CN\"");
        zhTwPageHtml.Should().Contain("href=\"../../about/\"");

        var zhTwWorkHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "zh-TW",
            "works",
            "2026",
            "portfolio",
            "index.html"));
        zhTwWorkHtml.Should().Contain("""data-bocchi-page-hrefs=""");
        zhTwWorkHtml.Should().NotContain("""data-bocchi-language-switch""");
        zhTwWorkHtml.Should().Contain("""data-bocchi-translation-notice""");
        zhTwWorkHtml.Should().Contain("href=\"../../../../works/2026/portfolio/\"");

        var soloHtml = await File.ReadAllTextAsync(Path.Combine(
            fixture.Layout.PublicOutputDirectory,
            "solo",
            "index.html"));
        soloHtml.Should().NotContain("""data-bocchi-page-hrefs=""");
        soloHtml.Should().NotContain("""data-bocchi-translation-notice""");
    }

    private static Dictionary<string, string?> ReadSitemap(string path)
    {
        XNamespace sitemap = "http://www.sitemaps.org/schemas/sitemap/0.9";
        return XDocument.Load(path).Root!.Elements(sitemap + "url")
            .ToDictionary(
                entry => new Uri(entry.Element(sitemap + "loc")!.Value).AbsolutePath.TrimStart('/'),
                entry => entry.Element(sitemap + "lastmod")?.Value);
    }

    private static async Task<JsonElement[]> ReadThemeInputArrayAsync(TestWorkspaceFixture fixture, string fileName)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(fixture.Layout.ThemeInputDirectory, fileName));
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("data").EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    /// <summary>读取 Menu tree 根节点，验证 Page 多语言 variant 不会让 navigation target 冲突。</summary>
    private static async Task<JsonElement[]> ReadNavigationItemsAsync(TestWorkspaceFixture fixture)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(fixture.Layout.ThemeInputDirectory, "navigation.json"));
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    /// <summary>构造同一 group 的主语言与繁中 variant，让 URL、SEO 与 Sitemap 测试共享事实。</summary>
    private static async Task SeedMultilingualContentAsync(TestWorkspaceFixture fixture)
    {
        await File.WriteAllTextAsync(fixture.Layout.Workspace.SiteSettingsFile, """
            title: SEO Site
            defaultTitle: SEO Site
            description: Multilingual SEO test site
            language: zh-CN
            timeZone: Asia/Shanghai
            baseUrl: https://bocchi.example/
            copyright: Copyright © 2026 SEO Site.

            author:
              name: Author

            social: []
            defaultThemeId: bocchi-mono
            enableRss: true
            enableSitemap: true
            enableSearch: true
            """);
        await File.WriteAllTextAsync(fixture.Layout.Workspace.NavigationFile, """
            items:
              - id: about
                label: About
                target:
                  type: page
                  value: about
                children: []
            """);

        await File.WriteAllTextAsync(
            Path.Combine(fixture.Layout.Workspace.PostsDirectory, "2025", "hello", "index.zh-TW.md"),
            """
            ---
            title: Hello Traditional
            slug: hello
            status: Published
            language: zh-TW
            publishedAt: 2026-01-01T01:20:00+08:00
            updatedAt: 2026-01-02T02:20:00+08:00
            localization:
              translationOf:
                language: zh-CN
            ---
            Body in Traditional Chinese.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(fixture.Layout.Workspace.PagesDirectory, "about", "index.zh-TW.md"),
            """
            ---
            title: About Traditional
            slug: about
            status: Published
            language: zh-TW
            localization:
              translationOf:
                language: zh-CN
            ---
            About body in Traditional Chinese.
            """);

        var workDir = Path.Combine(fixture.Layout.Workspace.WorksDirectory, "2026", "portfolio");
        Directory.CreateDirectory(workDir);
        await File.WriteAllTextAsync(
            Path.Combine(workDir, "index.md"),
            """
            ---
            title: Portfolio
            slug: portfolio
            status: Published
            role: Maker
            ---
            Portfolio body.
            """);
        await File.WriteAllTextAsync(
            Path.Combine(workDir, "index.zh-TW.md"),
            """
            ---
            title: Portfolio Traditional
            slug: portfolio
            status: Published
            language: zh-TW
            localization:
              translationOf:
                language: zh-CN
            ---
            Portfolio body in Traditional Chinese.
            """);
    }

    /// <summary>补一条没有同组 variant 的内容，验证默认 Theme 不输出空语言切换控件。</summary>
    private static async Task SeedSingleLanguagePageAsync(TestWorkspaceFixture fixture)
    {
        var soloDir = Path.Combine(fixture.Layout.Workspace.PagesDirectory, "solo");
        Directory.CreateDirectory(soloDir);
        await File.WriteAllTextAsync(
            Path.Combine(soloDir, "index.md"),
            """
            ---
            title: Solo
            slug: solo
            status: Published
            ---
            Solo body.
            """);
    }

    /// <summary>让 Theme Context 明确包含主语言和非主语言，供默认 Theme 输出当前页面语言。</summary>
    private static BuildLocalizationOptions CreateLocalizationOptions()
        => new()
        {
            PrimaryLanguage = "zh-CN",
            EnabledLanguages =
            [
                new BuildLanguageRecord
                {
                    Code = "zh-CN",
                    NativeName = "简体中文",
                    EnglishName = "Simplified Chinese",
                },
                new BuildLanguageRecord
                {
                    Code = "zh-TW",
                    NativeName = "繁體中文",
                    EnglishName = "Traditional Chinese",
                },
            ],
        };
}
