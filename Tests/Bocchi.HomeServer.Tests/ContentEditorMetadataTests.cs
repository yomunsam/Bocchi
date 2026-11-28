using System.Reflection;

using Bocchi.ContentModel;
using Bocchi.HomeServer.Components.Pages.Admin.Content;
using Bocchi.HomeServer.Services;
using Bocchi.Workspace;
using Bocchi.Workspace.Content;

namespace Bocchi.HomeServer.Tests;

/// <summary>ContentEditor 把结构化字段写回 frontmatter 时的回归测试。</summary>
public sealed class ContentEditorMetadataTests
{
    private const string PostPath = "posts/2026/hello/index.md";

    /// <summary>标签框没动过时，写错的标量 tags 必须原样保留，不能被改成空列表。</summary>
    [Fact]
    public void UntouchedTagsBox_KeepsScalarTagsLine()
    {
        var editor = LoadEditor("title: Hello\nslug: hello\nstatus: draft\ntags: a, b");

        var yaml = BuildYaml(editor);

        yaml.Should().Contain("tags: a, b");
        yaml.Should().NotContain("tags: []");
    }

    /// <summary>用户改了标签框，就按输入写回 sequence。</summary>
    [Fact]
    public void EditedTagsBox_WritesSequence()
    {
        var editor = LoadEditor("title: Hello\nslug: hello\nstatus: draft\ntags: a, b");
        SetField(editor, "_tagsText", "x, y");

        var yaml = BuildYaml(editor);

        yaml.Should().Contain("- x").And.Contain("- y");
        yaml.Should().NotContain("a, b");
    }

    /// <summary>旧名称回显为 slug，同名冲突优先采用 slug，树外的值原样保存并显示提示。</summary>
    [Theory]
    [InlineData("随笔", "essays", false)]
    [InlineData("ESSAYS", "essays", false)]
    [InlineData("手写分类", "手写分类", true)]
    public void PostCategory_LoadsAndSavesStableSelection(string original, string expected, bool unavailable)
    {
        CategoryTreeNode[] roots = [new("first", "essays", "other", [new("second", "随笔", "essays", [])])];
        var editor = LoadEditor($"title: Hello\ncategory: {original}", categories: roots);

        typeof(ContentEditor).GetField("_category", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(editor).Should().Be(expected);
        typeof(ContentEditor).GetProperty("CategoryUnavailable", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(editor).Should().Be(unavailable);
        BuildYaml(editor).Should().Contain($"category: {expected}");
    }

    /// <summary>作品表单编辑标题时保留手写分类和扩展字段。</summary>
    [Fact]
    public void WorkMetadata_PreservesCategoryAndUnknownFields()
    {
        var editor = LoadEditor("title: Hello\ncategory: web-apps\ncustom:\n  color: red", "works/2026/hello/index.md");
        SetField(editor, "_title", "Edited");

        BuildYaml(editor).Should().Contain("title: Edited").And.Contain("category: web-apps")
            .And.Contain("custom:\n  color: red");
    }

    /// <summary>实际工作区启用的语言及系统路由不可被页面占用。</summary>
    [Fact]
    public void PageSlug_RejectsReservedRoutesAndEnabledLanguages()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var layout = new BocchiDataLayout(root.FullName);
            Directory.CreateDirectory(layout.Workspace.SiteDirectory);
            File.WriteAllText(layout.Workspace.LocalizationFile, """
                primaryLanguage: zh-CN
                enabledLanguages:
                  - code: zh-CN
                  - code: en-US
                """);
            var service = new ContentEditingService(layout, new MarkdownPipeline(), TimeProvider.System);
            foreach (var slug in new[] { "search", "404", "feed.xml", "sitemap.xml", "robots.txt", "search-index.json", ".well-known", "en-us", "zh-cn" })
            {
                service.ValidateNewUrlSlug(ContentKind.Page, slug).Issue.Should().Be(ContentSlugValidationIssue.ReservedRoute, slug);
                service.ValidateUrlSlug(ContentKind.Page, null, slug).Issue.Should().Be(ContentSlugValidationIssue.ReservedRoute, slug);
            }

            service.ValidateNewUrlSlug(ContentKind.Page, "ja-jp").IsAvailable.Should().BeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void WorkFields_SaveChangesAndKeepExtensions()
    {
        var editor = LoadEditor("""
            title: Old
            category: 软件
            role: Designer
            period: 2025
            stack: [Go]
            cover: assets/old.png
            featured: true
            links: [{label: Old, url: /old/}]
            client: Acme
            """, "works/2026/hello/index.md", [new("software", "软件", "software", [])]);
        SetField(editor, "_role", "Lead");
        SetField(editor, "_period", "2026");
        SetField(editor, "_stack", "Rust, SQL");
        SetField(editor, "_coverPath", "assets/new.jpg");
        SetField(editor, "_linksText", "Demo | https://demo.example/");
        SetField(editor, "_featured", false);
        BuildYaml(editor).Should().Contain("category: software").And.Contain("role: Lead")
            .And.Contain("period: 2026").And.Contain("- Rust").And.Contain("- SQL")
            .And.Contain("cover: assets/new.jpg").And.Contain("featured: false").And.Contain("label: Demo")
            .And.Contain("url: https://demo.example/").And.Contain("client: Acme");
    }

    [Theory]
    [InlineData("assets/new.jpg")]
    [InlineData("")]
    public void PostCover_CanReplaceOrRemove(string cover)
    {
        var editor = LoadEditor("title: Hello\ncover: assets/old.jpg\ncustom: keep");
        SetField(editor, "_coverPath", cover);
        var yaml = BuildYaml(editor);
        yaml.Should().Contain("custom: keep").And.NotContain("assets/old.jpg");
        if (cover.Length == 0) yaml.Should().NotContain("cover:");
        else yaml.Should().Contain("cover: assets/new.jpg");
    }

    [Fact]
    public void NoteFields_EditTagsAndStatusKeepOriginalId()
    {
        var editor = LoadEditor("id: text1234\npublishedAt: 2026-06-20T10:00:00Z\nstatus: published\nclient: Acme",
            "notes/2026/0620/1000-text1234/index.md");
        SetField(editor, "_slug", "attempted-rename");
        SetField(editor, "_tagsText", "world");
        SetField(editor, "_status", "Archived");
        SetField(editor, "_statusTouched", true);
        BuildYaml(editor).Should().Contain("id: text1234").And.Contain("- world").And.Contain("status: archived")
            .And.Contain("client: Acme").And.NotContain("slug:").And.NotContain("title:");
    }

    private static ContentEditor LoadEditor(string yaml, string path = PostPath, CategoryTreeNode[]? categories = null)
    {
        var editor = new ContentEditor { Path = path };
        if (categories is not null)
        {
            var options = typeof(ContentEditor).GetMethod("FlattenCategoryOptions", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [categories]);
            SetField(editor, path.StartsWith("works/", StringComparison.Ordinal) ? "_workCategories" : "_postCategories", options);
        }

        SetField(editor, "_yaml", yaml);
        typeof(ContentEditor)
            .GetMethod("LoadMetadataFromYaml", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string), typeof(string)])!
            .Invoke(editor, [yaml, "hello"]);
        return editor;
    }

    private static string BuildYaml(ContentEditor editor)
    {
        var method = typeof(ContentEditor).GetMethod(
            "TryBuildYamlFromFields",
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(bool), typeof(string).MakeByRefType(), typeof(string).MakeByRefType()])!;
        object?[] args = [false, null, null];
        var ok = (bool)method.Invoke(editor, args)!;
        ok.Should().BeTrue(args[2] as string);
        return (string)args[1]!;
    }

    private static void SetField(object target, string name, object? value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
