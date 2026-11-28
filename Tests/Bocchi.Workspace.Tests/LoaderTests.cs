using Bocchi.ContentModel;
using Bocchi.Workspace.Content;
using Bocchi.Workspace.Content.Loaders;
using Bocchi.Workspace.Scanning;

namespace Bocchi.Workspace.Tests;

public sealed class LoaderTests
{
    private static readonly MarkdownPipeline Markdown = new();

    private static ContentLocation Loc(string path) => new("/cs", path);

    [Fact]
    public void PostLoader_ParsesValidPost()
    {
        var raw = """
            ---
            title: Hello World
            slug: hello-world
            publishedAt: 2025-03-14T10:00:00+08:00
            tags: [intro, blog]
            categories: [random]
            ---

            正文第一段。

            第二段，引用 ![cover](assets/cover.jpg)。
            """;
        var loader = new PostLoader(Markdown);

        var result = loader.Load(Loc("posts/2025/hello-world/index.md"), "2025", "hello-world", raw, TimeSpan.FromHours(8));

        result.Errors.Should().BeEmpty();
        result.Document.Should().NotBeNull();
        result.Document!.Frontmatter.Title.Should().Be("Hello World");
        result.Document.Frontmatter.Slug.Should().Be("hello-world");
        result.Document.Frontmatter.PublishedAt.Should().Be(new DateTimeOffset(2025, 3, 14, 10, 0, 0, TimeSpan.FromHours(8)));
        result.Document.Frontmatter.Tags.Should().BeEquivalentTo("intro", "blog");
        result.Document.Body.Html.Should().Contain("<p>");
        result.Document.Body.ReferencedMedia.Should().ContainSingle(m => m.Path == "assets/cover.jpg");
    }

    [Fact]
    public void PostLoader_ParsesLanguageAndTranslationSource()
    {
        var raw = """
            ---
            title: 你好
            slug: hello
            language: zh-TW
            localization:
              group: posts/2025/hello
              translationOf:
                language: zh-CN
            ---
            你好。
            """;
        var loader = new PostLoader(Markdown);

        var result = loader.Load(
            Loc("posts/2025/hello/index.zh-TW.md"),
            "2025",
            "hello",
            raw,
            TimeSpan.FromHours(8),
            fileLanguage: "zh-TW",
            defaultLanguage: "zh-CN");

        result.Errors.Should().BeEmpty();
        result.Document!.Frontmatter.Language.Should().Be("zh-TW");
        result.Document.Frontmatter.Localization!.GroupId.Should().Be("posts/2025/hello");
        result.Document.Frontmatter.Localization.TranslationOf!.Language.Should().Be("zh-CN");
    }

    [Fact]
    public void PageLoader_ReportsLanguageFilenameMismatch()
    {
        var raw = """
            ---
            title: About
            slug: about
            language: en-US
            ---
            About.
            """;
        var loader = new PageLoader(Markdown);

        var result = loader.Load(
            Loc("pages/about/index.zh-CN.md"),
            "about",
            raw,
            fileLanguage: "zh-CN",
            defaultLanguage: "zh-CN");

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "CONTENT_LANGUAGE_FILENAME_MISMATCH");
    }

    [Fact]
    public void PostLoader_ReportsMissingTitleAsError()
    {
        var raw = "---\nslug: x\n---\nbody\n";
        var loader = new PostLoader(Markdown);

        var result = loader.Load(Loc("posts/2025/x/index.md"), "2025", "x", raw, TimeSpan.FromHours(8));

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "POST_MISSING_TITLE" && e.Severity == ContentErrorSeverity.Error);
    }

    [Fact]
    public void PostLoader_ReportsInvalidYaml()
    {
        var raw = "---\ntitle: [unterminated\n---\nbody";
        var loader = new PostLoader(Markdown);

        var result = loader.Load(Loc("posts/2025/x/index.md"), "2025", "x", raw, TimeSpan.FromHours(8));

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "POST_INVALID_YAML");
    }

    [Fact]
    public void NoteLoader_ParsesDirectoryNoteIdAndFrontmatter()
    {
        var raw = """
            ---
            id: k7p9xq2m
            publishedAt: 2025-03-14T12:30:00+08:00
            status: Published
            media:
              - assets/photo.jpg
              - path: assets/manual.pdf
                alt: Manual
            ---
            今天阳光不错。
            """;
        var loader = new NoteLoader(Markdown);

        var result = loader.Load(Loc("notes/2025/0314/1230-k7p9xq2m/index.md"), "2025",
            "0314", "1230-k7p9xq2m", raw, TimeSpan.FromHours(8));

        result.Document.Should().NotBeNull();
        result.Document!.Frontmatter.Id.Should().Be("k7p9xq2m");
        result.Document!.Frontmatter.PublishedAt.Should().Be(
            new DateTimeOffset(2025, 3, 14, 12, 30, 0, TimeSpan.FromHours(8)));
        result.Document.Frontmatter.Text.Should().Be("今天阳光不错。");
        result.Document.Frontmatter.Media.Should().Contain(m => m.Path == "assets/photo.jpg");
        result.Document.Frontmatter.Media.Should().Contain(m => m.Path == "assets/manual.pdf" && m.Alt == "Manual");
    }

    [Theory]
    [InlineData("", "NOTE_NO_FRONTMATTER")]
    [InlineData("---\npublishedAt: 2025-03-14T12:30:00+08:00\n---\nbody", "NOTE_MISSING_ID")]
    [InlineData("---\nid: ABCD1234\n---\nbody", "NOTE_INVALID_ID")]
    [InlineData("---\nid: k7p9xq2n\n---\nbody", "NOTE_ID_DIRECTORY_MISMATCH")]
    public void NoteLoader_ValidatesRequiredShortId(string raw, string expectedCode)
    {
        var loader = new NoteLoader(Markdown);

        var result = loader.Load(
            Loc("notes/2025/0314/1230-k7p9xq2m/index.md"),
            "2025",
            "0314",
            "1230-k7p9xq2m",
            string.IsNullOrEmpty(raw) ? "body" : raw,
            TimeSpan.FromHours(8));

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == expectedCode);
    }

    [Fact]
    public void NoteLoader_RejectsEmptyBody()
    {
        var raw = "---\nid: k7p9xq2m\n---\n   \n";
        var loader = new NoteLoader(Markdown);

        var result = loader.Load(Loc("notes/2025/0314/1230-k7p9xq2m/index.md"), "2025", "0314", "1230-k7p9xq2m", raw, TimeSpan.Zero);

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "NOTE_EMPTY_BODY");
    }

    [Fact]
    public void PageLoader_ReadsTemplateAndDefaultsToNormal()
    {
        var loader = new PageLoader(Markdown);
        var withTemplate = """
            ---
            title: About
            slug: about
            status: Published
            template: about
            ---
            About body.
            """;
        var withoutTemplate = """
            ---
            title: FAQ
            slug: faq
            status: Published
            ---
            FAQ body.
            """;

        var about = loader.Load(Loc("pages/about/index.md"), "about", withTemplate);
        var faq = loader.Load(Loc("pages/faq/index.md"), "faq", withoutTemplate);

        about.Errors.Should().BeEmpty();
        about.Document!.Frontmatter.Template.Should().Be("about");
        faq.Errors.Should().BeEmpty();
        faq.Document!.Frontmatter.Template.Should().Be("normal");
    }


    [Fact]
    public void PageLoader_ReadsCoverTagsAndLinks()
    {
        var loader = new PageLoader(Markdown);
        var raw = """
            ---
            title: About
            slug: about
            status: Published
            template: about
            cover: media/portrait.jpg
            tags: [maker, design]
            links:
              - label: GitHub
                url: https://github.com/example
              - label: Blog
                url: https://example.com
            ---
            Hello.
            """;

        var result = loader.Load(Loc("pages/about/index.md"), "about", raw);

        result.Errors.Should().BeEmpty();
        var page = result.Document!.Frontmatter;
        page.Cover.Should().NotBeNull();
        page.Cover!.Path.Should().Be("media/portrait.jpg");
        page.Tags.Should().Equal("maker", "design");
        page.Links.Should().HaveCount(2);
        page.Links[0].Should().Be(new WorkLink("GitHub", "https://github.com/example"));
        page.Links[1].Should().Be(new WorkLink("Blog", "https://example.com"));
    }

    [Fact]
    public void PageLoader_RejectsDangerousLinkSchemes()
    {
        var loader = new PageLoader(Markdown);
        var raw = """
            ---
            title: About
            slug: about
            status: Published
            links:
              - label: XSS
                url: javascript:alert(1)
              - label: Ok
                url: https://example.com
            ---
            Hello.
            """;

        var result = loader.Load(Loc("pages/about/index.md"), "about", raw);

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "PAGE_INVALID_LINK" && e.Message.Contains("危险协议", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("category: web-apps\n", "web-apps")]
    [InlineData("", null)]
    public void WorkLoader_ReadsOptionalCategory(string categoryField, string? expected)
    {
        var raw = $"---\ntitle: Piece\nstatus: Published\n{categoryField}---\nBody.";
        var result = new WorkLoader(Markdown).Load(Loc("works/2025/piece/index.md"), "2025", "piece", raw);

        result.Errors.Should().BeEmpty();
        result.Document!.Frontmatter.Category.Should().Be(expected);
    }

    [Fact]
    public void WorkLoader_RejectsDataSchemeLinks()
    {
        var loader = new WorkLoader(Markdown);
        var raw = """
            ---
            title: Piece
            slug: piece
            status: Published
            links:
              - label: Bad
                url: data:text/html,hi
              - label: Mail
                url: mailto:hi@example.com
              - label: Rel
                url: /works/piece
            ---
            Body.
            """;

        var result = loader.Load(Loc("works/2025/piece/index.md"), "2025", "piece", raw);

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "WORK_INVALID_LINK" && e.Message.Contains("危险协议", StringComparison.Ordinal));
    }

    [Fact]
    public void ContentLinkUrl_AllowsHttpHttpsMailtoAndRelative_RejectsDangerous()
    {
        ContentLinkUrl.IsAllowed("https://example.com/a").Should().BeTrue();
        ContentLinkUrl.IsAllowed("http://example.com").Should().BeTrue();
        ContentLinkUrl.IsAllowed("mailto:a@b.c").Should().BeTrue();
        ContentLinkUrl.IsAllowed("/about").Should().BeTrue();
        ContentLinkUrl.IsAllowed("./local").Should().BeTrue();
        ContentLinkUrl.IsAllowed("../up").Should().BeTrue();
        ContentLinkUrl.IsAllowed("docs/guide").Should().BeTrue();

        ContentLinkUrl.IsAllowed("javascript:alert(1)").Should().BeFalse();
        ContentLinkUrl.IsAllowed("data:text/html,x").Should().BeFalse();
        ContentLinkUrl.IsAllowed("vbscript:msgbox(1)").Should().BeFalse();
        ContentLinkUrl.IsAllowed("file:///etc/passwd").Should().BeFalse();
        ContentLinkUrl.IsAllowed("//evil.example/x").Should().BeFalse();
        ContentLinkUrl.IsAllowed("").Should().BeFalse();
    }

    [Fact]
    public void FriendLinksLoader_ParsesShortAndFullForms()
    {
        var yaml = """
            friends:
              - name: Alice
                url: https://alice.example
              - name: Bob
                url: https://bob.example
                description: Bob's blog
                tags: [tech]
            """;

        var result = FriendLinksLoader.Load(Loc("friends/friends.yaml"), yaml);

        result.Errors.Should().BeEmpty();
        result.Document.Should().NotBeNull();
        result.Document!.Should().HaveCount(2);
        result.Document![1].Description.Should().Be("Bob's blog");
        result.Document![1].Tags.Should().ContainSingle(t => t == "tech");
    }

    [Fact]
    public void PostLoader_WarnsWhenTagsIsAScalar()
    {
        var raw = "---\ntitle: T\ntags: a, b\n---\nbody\n";

        var result = new PostLoader(Markdown).Load(Loc("posts/2025/t/index.md"), "2025", "t", raw, TimeSpan.Zero);

        result.Document.Should().NotBeNull();
        result.Document!.Frontmatter.Tags.Should().BeEmpty();
        result.Errors.Should().ContainSingle(e => e.Code == "POST_TAGS_NOT_A_LIST" && e.Severity == ContentErrorSeverity.Warning);
    }

    [Fact]
    public void FriendLinksLoader_RejectsTopLevelSequence()
    {
        var result = FriendLinksLoader.Load(Loc("friends/friends.yaml"), "- name: Alice\n  url: https://alice.example\n");

        result.Errors.Should().Contain(e => e.Code == "FRIENDS_INVALID_SHAPE");
    }

    [Fact]
    public void FriendLinksLoader_RejectsItemWithoutNameOrUrl()
    {
        var yaml = "friends:\n  - name: Alice\n";

        var result = FriendLinksLoader.Load(Loc("friends/friends.yaml"), yaml);

        result.Errors.Should().Contain(e => e.Code == "FRIEND_MISSING_FIELD");
    }

    [Fact]
    public void SiteSettingsLoader_RequiresTitleAndFallsBackWhenBaseUrlIsMissing()
    {
        var yaml = "language: en\n";

        var result = SiteSettingsLoader.Load(Loc("site/site.yaml"), yaml, null, null);

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "SITE_MISSING_TITLE");
        result.Errors.Should().NotContain(e => e.Code == "SITE_MISSING_BASEURL");
    }

    [Fact]
    public void SiteSettingsLoader_UsesLocalhostFallbackWhenBaseUrlIsBlank()
    {
        var yaml = """
            title: Demo
            baseUrl: ""
            """;

        var result = SiteSettingsLoader.Load(Loc("site/site.yaml"), yaml, null, null);

        result.Errors.Should().BeEmpty();
        result.Document.Should().NotBeNull();
        result.Document!.BaseUrl.Should().Be(new Uri("http://localhost/"));
    }

    [Fact]
    public void SiteSettingsLoader_PrefersNavigationFileOverInlineNavigation()
    {
        var siteYaml = """
            title: Demo
            defaultTitle: Demo Default
            baseUrl: https://demo.example/
            copyright: Copyright © 2026 Demo.
            navigation:
              - id: inline-a
                label: A
                target:
                  type: builtin
                  value: home
            """;
        var navYaml = """
            items:
              - id: nav-b
                label: B
                target:
                  type: page
                  value: b
              - id: nav-c
                label: C
                target:
                  type: builtin
                  value: posts
            """;

        var result = SiteSettingsLoader.Load(
            Loc("site/site.yaml"), siteYaml,
            Loc("site/navigation.yaml"), navYaml);

        result.Errors.Should().BeEmpty();
        result.Document!.DefaultTitle.Should().Be("Demo Default");
        result.Document.CopyrightNotice.Should().Be("Copyright © 2026 Demo.");
        result.Document!.Navigation.Should().HaveCount(2);
        result.Document.Navigation[0].Label.Should().Be("B");
        result.Document.Navigation[0].Target!.Type.Should().Be("page");
        result.Document.Navigation[0].Target!.Value.Should().Be("b");
    }

    [Fact]
    public void SiteSettingsLoader_AllowsNavigationItemWithoutTarget()
    {
        var siteYaml = """
            title: Demo
            baseUrl: https://demo.example/
            """;
        var navYaml = """
            items:
              - id: group
                label: More
                children:
                  - id: posts
                    target:
                      type: builtin
                      value: posts
                    children: []
            """;

        var result = SiteSettingsLoader.Load(
            Loc("site/site.yaml"), siteYaml,
            Loc("site/navigation.yaml"), navYaml);

        result.Errors.Should().BeEmpty();
        var group = result.Document!.Navigation.Single();
        group.Target.Should().BeNull();
        group.Children.Single().Target!.Type.Should().Be("builtin");
    }

    [Fact]
    public void SiteSettingsLoader_MissingFormatVersion_TreatedAsCurrent()
    {
        var yaml = """
            title: Demo
            baseUrl: https://demo.example/
            """;

        var result = SiteSettingsLoader.Load(Loc("site/site.yaml"), yaml, null, null);

        result.Errors.Should().BeEmpty();
        result.Document.Should().NotBeNull();
    }

    [Fact]
    public void SiteSettingsLoader_NewerFormatVersion_Refuses()
    {
        var yaml = """
            formatVersion: 99
            title: Demo
            baseUrl: https://demo.example/
            """;

        var result = SiteSettingsLoader.Load(Loc("site/site.yaml"), yaml, null, null);

        result.Document.Should().BeNull();
        result.Errors.Should().Contain(e => e.Code == "SITE_FORMAT_VERSION_UNSUPPORTED");
    }

    [Fact]
    public void SiteSettingsLoader_ExplicitFormatVersionOne_Accepted()
    {
        var yaml = """
            formatVersion: 1
            title: Demo
            baseUrl: https://demo.example/
            """;

        var result = SiteSettingsLoader.Load(Loc("site/site.yaml"), yaml, null, null);

        result.Errors.Should().BeEmpty();
        result.Document.Should().NotBeNull();
    }
}
