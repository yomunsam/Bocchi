using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

using Bocchi.ContentModel;
using Bocchi.Workspace;
using Bocchi.HomeServer.Services;
using Bocchi.Workspace.State;

namespace Bocchi.HomeServer.Tests;

public sealed class HomeServerSmokeTests : IClassFixture<IsolatedDataRootWebApplicationFactory>
{
    private readonly IsolatedDataRootWebApplicationFactory _factory;

    public HomeServerSmokeTests(IsolatedDataRootWebApplicationFactory factory)
    {
        _factory = factory;
    }

    /// <summary>实际 CLI 构建读取运行中的 workspace，分类修改下次生效，坏版本保留原文件和上次输出。</summary>
    [Fact]
    public async Task BuildCli_RefreshesWorkspaceAndRejectsInvalidVersion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var layout = services.GetRequiredService<BocchiDataLayout>();
        var directory = Path.Combine(layout.Workspace.WorksDirectory, "2026", "portfolio");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "index.md"),
            "---\ntitle: Portfolio\nstatus: Published\ncategory: web-apps\n---\nA published work.", cancellationToken);
        var categories = """
            trees:
              - scope: Work
                roots:
                  - name: Web projects
                    slug: web-apps
            """;
        await File.WriteAllTextAsync(layout.Workspace.CategoriesFile, categories, cancellationToken);
        var options = new BuildCliOptions();
        (await BuildCli.RunAsync(services, options, cancellationToken)).Should().Be(0);
        var output = Path.Combine(layout.PublicOutputDirectory, "works", "categories", "web-apps", "index.html");
        (await File.ReadAllTextAsync(output, cancellationToken)).Should().Contain("Web projects").And.Contain("Portfolio");

        await File.WriteAllTextAsync(layout.Workspace.CategoriesFile,
            categories.Replace("Web projects", "New projects", StringComparison.Ordinal), cancellationToken);
        (await BuildCli.RunAsync(services, options, cancellationToken)).Should().Be(0);
        var lastGoodOutput = await File.ReadAllTextAsync(output, cancellationToken);
        lastGoodOutput.Should().Contain("New projects");

        const string badSite = "formatVersion: abc\n";
        await File.WriteAllTextAsync(layout.Workspace.SiteSettingsFile, badSite, cancellationToken);
        var build = () => BuildCli.RunAsync(services, options, cancellationToken);
        await build.Should().ThrowAsync<InvalidOperationException>().WithMessage("*formatVersion*");
        (await File.ReadAllTextAsync(layout.Workspace.SiteSettingsFile, cancellationToken)).Should().Be(badSite);
        (await File.ReadAllTextAsync(output, cancellationToken)).Should().Be(lastGoodOutput);
    }

    [Fact]
    public async Task HealthEndpoint_ReturnsHealthy()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/healthz");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Be("Healthy");
    }

    [Fact]
    public async Task RootPage_RendersHomeServerShell()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        // 新版首页的关键骨架：页头 + 快捷动作 + composer + 预览卡 + 最近更新。
        body.Should().Contain("bocchi-page-intro");
        body.Should().Contain("bocchi-quick-actions");
        body.Should().Contain("bocchi-composer");
        body.Should().Contain("bocchi-preview-card");
        body.Should().Contain("bocchi-recent");
        body.Should().Contain("bocchi-menu-control--appearance");
        body.Should().Contain("data-bocchi-appearance-option=\"auto\"");
        body.Should().NotContain("bocchi-appearance-select");
        body.Should().NotContain("Ctrl K");
        body.Should().Contain("Write a post");
        body.Should().NotContain("No fact-checking required.");
        body.Should().NotContain("Good to see you.");
        body.Should().NotContain("Setup complete");
    }

    [Fact]
    public async Task DashboardPages_RenderDocumentTitles()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var expectedTitles = new Dictionary<string, string>
        {
            ["/Admin"] = "Overview · Bocchi",
            ["/Admin/Posts"] = "Posts · Bocchi",
            ["/Admin/Site/Categories"] = "Category tree · Bocchi",
        };

        foreach (var (path, title) in expectedTitles)
        {
            var response = await client.GetAsync(path);

            response.EnsureSuccessStatusCode();
            var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            body.Should().Contain($"<title>{title}</title>");
        }
    }

    [Fact]
    public async Task WorkspacePage_RendersAndShowsConfiguredRoot()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Content");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("工作区");
        body.Should().Contain(_factory.DataRoot);
        body.Should().Contain("Connect content repository");
        body.Should().Contain("Create new content repository");
        body.Should().Contain("Connect empty repository");
        body.Should().Contain("Import existing repository");
        body.Should().Contain("Generic Git URL");
    }

    [Fact]
    public async Task ContentKindPages_RenderManualWorkspaceRefreshAction()
    {
        using var client = await _factory.CreateAdminClientAsync();

        foreach (var path in new[] { "/Admin/Posts", "/Admin/Notes", "/Admin/Works", "/Admin/Pages" })
        {
            var response = await client.GetAsync(path);

            response.EnsureSuccessStatusCode();
            var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            body.Should().Contain("bocchi-kind-action--refresh");
            body.Should().Contain("Refresh workspace index");
        }
    }

    /// <summary>文章列表应按 localization group 收口为主行，并在展开层保留各语言 variant 入口。</summary>
    [Fact]
    public async Task ContentKindPage_RendersLocalizationVariantContext()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<LocalizationSettingsService>()
                .SaveAsync("zh-CN", ["zh-CN", "en-US"], []);

            var postDir = Path.Combine(factory.DataRoot, "workspace", "posts", "2026", "second-post");
            Directory.CreateDirectory(postDir);
            await File.WriteAllTextAsync(Path.Combine(postDir, "index.md"), """
                ---
                title: 第二篇文章
                slug: second-post
                status: Published
                ---
                中文正文。
                """);
            await File.WriteAllTextAsync(Path.Combine(postDir, "index.en-US.md"), """
                ---
                title: Second post
                slug: second-post
                status: Published
                language: en-US
                localization:
                  translationOf:
                    language: zh-CN
                ---
                English body.
                """);
            await services.GetRequiredService<Bocchi.Workspace.Scanning.ContentScanner>().ScanAsync();
        }

        var response = await client.GetAsync("/Admin/Posts");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("第二篇文章");
        body.Should().Contain("Second post");
        body.Should().Contain("简体中文");
        body.Should().Contain("English");
        body.Should().Contain("Native");
        body.Should().Contain("Translation from 简体中文");
        body.Should().Contain("2 language versions");
        CountOccurrences(body, "2 language versions").Should().Be(1);
        body.Should().Contain("bocchi-content-item bocchi-content-item--grouped");
        body.Should().NotMatchRegex("""bocchi-content-item bocchi-content-item--grouped[\s\S]*?bocchi-content-item__actions[\s\S]*?bocchi-content-item__variants""");
        body.Should().Contain("bocchi-content-item__variants");
        body.Should().MatchRegex("<span[^>]*class=\"bocchi-content-item__group-path\"[^>]*>posts/2026/second-post</span>");
        body.Should().MatchRegex("<span[^>]*class=\"bocchi-content-item__variant-path\"[^>]*>index\\.md</span>");
        body.Should().MatchRegex("<span[^>]*class=\"bocchi-content-item__variant-path\"[^>]*>index\\.en-US\\.md</span>");
        body.Should().Contain("data-bocchi-tooltip=\"Site primary language\"");
        body.Should().Contain("data-bocchi-tooltip=\"Declared as an independently written language version, not a direct translation.\"");
        body.Should().NotContain("title=\"Site primary language\"");

        var workspaceResponse = await client.GetAsync("/Admin/Content?kind=Post");
        workspaceResponse.EnsureSuccessStatusCode();
        var workspaceBody = WebUtility.HtmlDecode(await workspaceResponse.Content.ReadAsStringAsync());
        workspaceBody.Should().Contain("Second post");
        workspaceBody.Should().Contain("第二篇文章");
        workspaceBody.Should().Contain("bocchi-workspace-variants");
        workspaceBody.Should().MatchRegex("<code[^>]*>posts/2026/second-post</code>");
        workspaceBody.Should().Contain("data-bocchi-tooltip=\"Site primary language\"");
    }

    [Fact]
    public async Task EditorDraftService_CreatesPostAndPageDraftsWithoutWorkspaceFiles()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using (await factory.CreateAdminClientAsync())
        {
        }

        using var scope = factory.Services.CreateScope();
        var drafts = scope.ServiceProvider.GetRequiredService<EditorDraftService>();

        var post = await drafts.CreateAsync(ContentKind.Post);
        var page = await drafts.CreateAsync(ContentKind.Page);

        post.Yaml.Should().Contain("status: draft");
        post.Markdown.Should().Contain("# New Post");
        page.Yaml.Should().Contain("template: normal");
        File.Exists(Path.Combine(factory.DataRoot, "state", "editor-drafts", post.DraftId, "content.md")).Should().BeTrue();
        File.Exists(Path.Combine(factory.DataRoot, "state", "editor-drafts", page.DraftId, "content.md")).Should().BeTrue();
        Directory.EnumerateFiles(Path.Combine(factory.DataRoot, "workspace"), "index.md", SearchOption.AllDirectories)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task ContentEditingService_ValidatesUnicodeSlugAndDuplicateScope()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using (await factory.CreateAdminClientAsync())
        {
        }

        using var scope = factory.Services.CreateScope();
        var editor = scope.ServiceProvider.GetRequiredService<ContentEditingService>();
        var drafts = scope.ServiceProvider.GetRequiredService<EditorDraftService>();
        var postDraft = await drafts.CreateAsync(ContentKind.Post);
        var pageDraft = await drafts.CreateAsync(ContentKind.Page);
        var post = await editor.CreateFromDraftAsync(
            ContentKind.Post,
            "title: 我的第一篇文章\nslug: 我的-第一篇文章\nstatus: draft",
            postDraft.Markdown,
            postDraft.AssetsDirectory);
        var page = await editor.CreateFromDraftAsync(
            ContentKind.Page,
            "title: About\nslug: about\nstatus: draft",
            pageDraft.Markdown,
            pageDraft.AssetsDirectory);

        var normalized = editor.ValidateUrlSlug(ContentKind.Post, post.RelativePath, " 我的 第一篇文章！");
        normalized.IsAvailable.Should().BeTrue();
        normalized.Slug.Should().Be("我的-第一篇文章");

        editor.ValidateNewUrlSlug(ContentKind.Post, "我的 第一篇文章")
            .IsAvailable.Should().BeFalse();
        editor.ValidateUrlSlug(ContentKind.Post, post.RelativePath, "我的 第一篇文章")
            .IsAvailable.Should().BeTrue();
        editor.ValidateUrlSlug(ContentKind.Page, page.RelativePath, "posts")
            .IsAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task ContentEditor_CreatePostDraftRendersMarkdownEditor()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using (var categoryScope = factory.Services.CreateScope())
        {
            var categories = categoryScope.ServiceProvider.GetRequiredService<CategoryTreeService>();
            await categories.SaveAsync(
                ContentKind.Post,
                [new CategoryTreeNode("design", "Design", "design", [])]);
        }

        var response = await client.GetAsync("/Admin/Content/Edit?kind=post");
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            response = await client.GetAsync(response.Headers.Location!.ToString());
        }

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("New Post");
        body.Should().Contain("bocchi-markdown-editor");
        body.Should().Contain("bocchi-codemirror-host");
        body.Should().Contain("data-bocchi-codemirror-host");
        body.Should().Contain("data-bocchi-markdown-image-mode=\"upload\"");
        body.Should().Contain("class=\"bocchi-editor-mobile-tabs\" role=\"group\"");
        body.Should().NotContain("class=\"bocchi-editor-mobile-tabs\" role=\"tablist\"");
        body.Should().NotContain("bocchi-editor-mobile-tabs__tab\" role=\"tab\"");
        body.Should().NotContain("bocchi-editor-commandbar__menu-panel\" role=\"menu\"");
        body.Should().NotContain("bocchi-markdown-toolbar__heading-panel\" role=\"menu\"");
        body.Should().NotMatchRegex("bocchi-editor-commandbar__menu-panel[\\s\\S]*role=\"menuitem\"");
        body.Should().NotMatchRegex("bocchi-markdown-toolbar__heading-panel[\\s\\S]*role=\"menuitem\"");
        body.Should().Contain("Unsaved draft");
        body.Should().Contain("Save draft");
        body.Should().Contain("Publish");
        body.Should().Contain("Advanced Frontmatter");
        body.Should().Contain("Content status");
        body.Should().Contain("Language & versions");
        body.Should().Contain("Save this draft before adding language versions.");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Posts\"[^>]*class=\"bocchi-nav-child active\"[^>]*aria-current=\"page\"");
        body.Should().Contain("Heading 2");
        body.Should().NotContain("value=\"Published\"");
        body.Should().NotContain("value=\"Archived\"");
        body.Should().Contain("Content settings");
        body.Should().Contain("AI assistant");
        body.Should().MatchRegex("""<option\s+value="design"[^>]*>Design</option>""");
        body.Should().NotContain("Choose Markdown to edit");

        var pageResponse = await client.GetAsync("/Admin/Content/Edit?kind=page");
        if (pageResponse.StatusCode == HttpStatusCode.Redirect)
        {
            pageResponse = await client.GetAsync(pageResponse.Headers.Location!.ToString());
        }

        pageResponse.EnsureSuccessStatusCode();
        body = WebUtility.HtmlDecode(await pageResponse.Content.ReadAsStringAsync());
        body.Should().Contain("Nothing to preview yet");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Pages\"[^>]*class=\"bocchi-nav-child active\"[^>]*aria-current=\"page\"");

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IContentStateStore>();
        var posts = await store.ListContentSummariesAsync(ContentKind.Post);
        posts.Should().BeEmpty();
        Directory.EnumerateFiles(Path.Combine(factory.DataRoot, "workspace", "posts"), "index.md", SearchOption.AllDirectories)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task ContentEditor_SavedPostRendersLanguageVersionsWidget()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        EditableContentFile saved;
        using (var scope = factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<LocalizationSettingsService>()
                .SaveAsync("zh-CN", ["zh-CN", "zh-TW"], []);
            var drafts = services.GetRequiredService<EditorDraftService>();
            var editor = services.GetRequiredService<ContentEditingService>();
            var scanner = services.GetRequiredService<Bocchi.Workspace.Scanning.ContentScanner>();
            var draft = await drafts.CreateAsync(ContentKind.Post);
            saved = await editor.CreateFromDraftAsync(
                ContentKind.Post,
                "title: Saved Language\nslug: saved-language\nstatus: draft",
                "Body\n",
                draft.AssetsDirectory);
            saved = await editor.SaveAsync(saved.RelativePath, saved.Yaml, saved.Markdown);
            await scanner.ScanAsync();
        }

        var response = await client.GetAsync(ContentEditingService.EditUrl(saved.RelativePath));

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("Language & versions");
        body.Should().Contain("No unsaved changes.");
        body.Should().NotContain("line positions changed.");
        body.Should().Contain("Current language");
        body.Should().Contain("Native");
        body.Should().Contain("Add language version");
        body.Should().Contain("简体中文");
        body.Should().Contain("Simplified Chinese");
        body.Should().NotContain("Simplified Chinese (zh-CN)");
    }

    [Fact]
    public async Task ContentEditor_SavedContentRewritesLocalAssetPreviewUrl()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        EditableContentFile saved;
        using (var scope = factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            var drafts = services.GetRequiredService<EditorDraftService>();
            var editor = services.GetRequiredService<ContentEditingService>();
            var draft = await drafts.CreateAsync(ContentKind.Post);
            Directory.CreateDirectory(draft.AssetsDirectory);
            await File.WriteAllBytesAsync(Path.Combine(draft.AssetsDirectory, "cover.png"), [1, 2, 3]);
            saved = await editor.CreateFromDraftAsync(
                ContentKind.Post,
                "title: Asset Preview\nslug: asset-preview\nstatus: draft",
                "![cover](assets/cover.png)\n",
                draft.AssetsDirectory);
        }

        var response = await client.GetAsync(ContentEditingService.EditUrl(saved.RelativePath));

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("data-bocchi-markdown-image-mode=\"upload\"");
        body.Should().Contain("/Admin/Content/Assets?path=" +
            Uri.EscapeDataString(saved.RelativePath.Replace('\\', '/')) +
            "&asset=assets%2Fcover.png");
        body.Should().NotContain("<img src=\"assets/cover.png\"");
    }

    [Fact]
    public async Task AdminRoute_RedirectsToSetupBeforeInitialization()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/Admin");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/Setup");
    }

    [Fact]
    public async Task AdminRoute_RedirectsToLoginAfterSetupWhenAnonymous()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using (await factory.CreateAdminClientAsync())
        {
        }
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await anonymous.GetAsync("/Admin");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Contain("/Account/Login");
    }

    [Fact]
    public async Task ProtectedPreview_RendersToolbarForAuthenticatedUser()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("bocchi-preview-toolbar");
        body.Should().Contain("Preview");
    }

    [Fact]
    public async Task SettingsHub_RendersSettingsChildNavigation()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-page-intro");
        body.Should().Contain("bocchi-quick-actions");
        body.Should().Contain("/Admin/Settings/Profile");
        body.Should().Contain("/Admin/Settings/Localization");
        body.Should().Contain("/Admin/Settings/Login");
        body.Should().Contain("/Admin/Settings/Integrations");
        body.Should().Contain("/Admin/Settings/System");
        body.Should().Contain("/Admin/Users");
        body.Should().Contain("Site profile");
        body.Should().Contain("Localization");
        body.Should().Contain("Third-party Login");
        body.Should().Contain("External integrations");
        body.Should().Contain("System");
        body.Should().NotContain("Site primary language");
        body.Should().NotContain("Save Theme config");
    }

    [Fact]
    public async Task SettingsProfilePage_RendersSiteProfileForm()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/Profile");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Settings/Profile\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"[^>]*aria-current=\"page\"");
        body.Should().Contain("Site profile");
        body.Should().Contain("Site name");
        body.Should().Contain("Default frontend URL");
        body.Should().Contain("Default frontend Theme");
        body.Should().Contain("<select");
        body.Should().Contain("Bocchi Mono");
        body.Should().Contain("Built-in Theme");
        body.Should().Contain("Save site profile");
        body.Should().NotContain("Dashboard appearance");
    }

    [Fact]
    public async Task SettingsLocalizationPage_RendersLocalizationEditors()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/Localization");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Settings/Localization\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"[^>]*aria-current=\"page\"");
        body.Should().NotMatchRegex("<a[^>]*href=\"/Admin/Settings/Profile\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"");
        body.Should().Contain("Site primary language");
        body.Should().Contain("Common theme text");
        body.Should().Contain("menu.home");
        body.Should().Contain("PrimaryUnprefixed");
        body.Should().Contain("value=\"/Admin/Settings/Localization\"");
        body.Should().NotContain("Save Theme config");
    }

    [Fact]
    public async Task SettingsLoginPage_RendersExternalLoginProviders()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/Login");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().Contain("Third-party login");
        body.Should().Contain("GitHub");
        body.Should().Contain("Open GitHub integration");
        body.Should().Contain("OpenID Connect");
        body.Should().Contain("Leave blank to keep existing secret");
    }

    [Fact]
    public async Task SettingsIntegrationsPage_RendersProviderEntry()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/Integrations");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Settings/Integrations\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"[^>]*aria-current=\"page\"");
        body.Should().Contain("External integrations");
        body.Should().Contain("Available integrations");
        body.Should().Contain("href=\"/Admin/Settings/Integrations/GitHub\"");
        body.Should().Contain("Open GitHub integration");
        body.Should().NotContain("GitHub OAuth App Client ID");
    }

    [Fact]
    public async Task SettingsGitHubIntegrationPage_RendersSettingsNavigationAndOAuthAppGuide()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/Integrations/GitHub");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Settings/Integrations\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"[^>]*aria-current=\"page\"");
        body.Should().Contain("href=\"/Admin/Settings\"");
        body.Should().Contain("href=\"/Admin/Settings/Integrations\"");
        body.Should().MatchRegex("<span[^>]*aria-current=\"page\"[^>]*>GitHub");
        body.Should().Contain("GitHub integration");
        body.Should().Contain("GitHub OAuth App integration");
        body.Should().Contain("View existing OAuth Apps");
        body.Should().Contain("GitHub OAuth App Client ID");
        body.Should().Contain("GitHub OAuth App Client secret");
        body.Should().Contain("https://github.com/settings/applications/new");
        body.Should().Contain("View publish settings");
        body.Should().Contain("Bocchi / External integrations / GitHub");
    }

    [Fact]
    public async Task SettingsSystemPage_RendersRuntimePaths()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Settings/System");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-settings-nav");
        body.Should().Contain("Database");
        body.Should().Contain("SQLite");
        body.Should().Contain("DataRoot");
        body.Should().Contain("Workspace");
        body.Should().Contain(_factory.DataRoot);
    }

    [Fact]
    public async Task SiteNavigationPage_RendersEditorAndSiteSidebarLinks()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var menu = scope.ServiceProvider.GetRequiredService<NavigationMenuService>();
            await menu.SaveAsync(
            [
                new NavigationEditorItem
                {
                    Id = "home",
                    TargetType = "builtin",
                    TargetValue = "home",
                },
            ]);
        }

        var response = await client.GetAsync("/Admin/Site/Navigation");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-page-intro");
        body.Should().Contain("Menu tree");
        body.Should().Contain("Menu item details");
        body.Should().Contain("Text mode");
        body.Should().Contain("Multi-language");
        body.Should().Contain("Add root item");
        body.Should().Contain("Navigation");
        body.Should().Contain("Theme customization");
    }

    [Fact]
    public async Task ThemeCustomizationPage_RendersSchemaEditorAndThemePrivateText()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Site/Theme");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-page-intro");
        body.Should().Contain("bocchi-theme-infobar");
        body.Should().Contain("Bocchi Mono");
        body.Should().Contain("id=\"theme-switcher\"");
        body.Should().Contain("aria-label=\"Active theme\"");
        body.Should().Contain("visual.accentColor");
        body.Should().Contain("首页");
        body.Should().Contain("bocchi-theme-tabs");
        body.Should().Contain("bocchi-theme-group-pills");
        body.Should().Contain("class=\"bocchi-theme-tabs\" role=\"group\"");
        body.Should().Contain("class=\"bocchi-theme-group-pills\" role=\"group\"");
        body.Should().Contain("bocchi-theme-field__control-prefix");
        body.Should().NotContain("class=\"bocchi-theme-tabs\" role=\"tablist\"");
        body.Should().NotContain("class=\"bocchi-theme-group-pills\" role=\"tablist\"");
        body.Should().NotContain("role=\"tab\"");
        body.Should().NotContain("role=\"listbox\"");
    }

    [Fact]
    public async Task ThemeCustomizationPage_RendersLocalizedDefaultsAsPlaceholders()
    {
        const string themeId = "localized-placeholder-theme";
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        await WriteLocalizedPlaceholderThemeAsync(factory.DataRoot, themeId);

        using (var scope = factory.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<SiteProfileSettingsService>();
            var current = await settings.GetAsync();
            await settings.SaveAsync(new SiteProfileSettingsUpdate
            {
                SiteName = current.SiteName,
                DefaultTitle = current.DefaultTitle,
                Description = current.Description,
                PublicBaseUrl = current.PublicBaseUrl,
                CopyrightNotice = current.CopyrightNotice,
                Language = current.Language,
                TimeZone = current.TimeZone,
                DefaultThemeId = themeId,
            });
        }

        var response = await client.GetAsync("/Admin/Site/Theme");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("Localized Placeholder Theme");
        // LocalizedText 默认值应进入对应语言的 placeholder，不能再把整段默认 JSON 泄漏到页面。
        body.Should().Contain("placeholder=\"默认标题\"");
        body.Should().Contain("placeholder=\"甲");
        body.Should().Contain("乙\"");
        body.Should().NotContain("{\"en-US\"");
        body.Should().NotContain("\\u2014");
    }

    [Fact]
    public async Task ThemeLibraryPage_RendersCatalogAndUploadInspection()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Site/Themes");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-themes-page");
        body.Should().Contain("Site themes");
        body.Should().Contain("Active theme");
        body.Should().Contain("Bocchi Mono");
        body.Should().Contain("Available themes");
        body.Should().Contain("Install theme");
        body.Should().Contain("Choose package");
    }

    [Fact]
    public async Task DashboardUiLanguageEndpoint_SetsCultureCookieAndRendersChineseSettings()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.PostAsync("/Admin/Settings/Localization/UiLanguage", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["uiLanguage"] = "zh-CN",
            ["returnUrl"] = "/Admin/Settings/Localization",
        }));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/Admin/Settings/Localization");

        var settings = await client.GetAsync("/Admin/Settings/Localization");
        settings.EnsureSuccessStatusCode();
        // Blazor prerender 会把非 ASCII 文案编码成 HTML entity；这里按浏览器看到的文本断言真实渲染结果。
        var body = WebUtility.HtmlDecode(await settings.Content.ReadAsStringAsync());
        body.Should().Contain("本地化");
        body.Should().Contain("站点主要语言");
        body.Should().Contain("Theme 通用文本");

        var home = await client.GetAsync("/Admin");
        home.EnsureSuccessStatusCode();
        body = WebUtility.HtmlDecode(await home.Content.ReadAsStringAsync());
        // 新版首页改用 Dashboard 主标题与站点预览卡作为中文渲染锚点。
        body.Should().Contain("下午好");
        body.Should().Contain("站点预览");
        body.Should().Contain("写文章");
        body.Should().NotContain("没有事实核对。");
        body.Should().NotContain("Setup 已完成");

        var editor = await client.GetAsync("/Admin/Content/Edit?kind=post");
        if (editor.StatusCode == HttpStatusCode.Redirect)
        {
            editor = await client.GetAsync(editor.Headers.Location!.ToString());
        }

        editor.EnsureSuccessStatusCode();
        body = WebUtility.HtmlDecode(await editor.Content.ReadAsStringAsync());
        body.Should().Contain("未保存草稿");
        body.Should().Contain("暂存");
        body.Should().Contain("发布");
        body.Should().Contain("高级 Frontmatter");
        body.Should().Contain("内容状态");
        body.Should().Contain("内容设置");
        body.Should().Contain("AI 助手");
        body.Should().Contain("二级标题");

        editor = await client.GetAsync("/Admin/Content/Edit?kind=page");
        if (editor.StatusCode == HttpStatusCode.Redirect)
        {
            editor = await client.GetAsync(editor.Headers.Location!.ToString());
        }

        editor.EnsureSuccessStatusCode();
        body = WebUtility.HtmlDecode(await editor.Content.ReadAsStringAsync());
        body.Should().Contain("还没有可预览内容");
    }

    [Fact]
    public async Task UsersPage_RendersRoleAndExternalLoginManagement()
    {
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Users");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("bocchi-page-intro");
        body.Should().Contain("bocchi-settings-nav");
        body.Should().MatchRegex("<a[^>]*href=\"/Admin/Users\"[^>]*class=\"bocchi-settings-nav__item bocchi-settings-nav__item--active\"[^>]*aria-current=\"page\"");
        body.Should().Contain("Remove Admin");
        body.Should().Contain("No external login bound.");
    }

    [Fact]
    public async Task EditorPage_RendersDiffConfirmationForContentFile()
    {
        _factory.SeedPublishedPostWithMedia();
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Content/Edit?path=posts%2F2026%2Fhello-preview%2Findex.md");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("bocchi-markdown-editor");
        body.Should().Contain("data-bocchi-codemirror-host");
        body.Should().Contain("data-bocchi-markdown-image-mode=\"upload\"");
        body.Should().Contain("Frontmatter");
        body.Should().Contain("Content status");
        body.Should().Contain("Withdraw");
        body.Should().Contain("Update");
        body.Should().Contain("Archive");
        body.Should().NotContain("value=\"Published\"");
        body.Should().NotContain("value=\"Archived\"");
        body.Should().Contain("Content settings");
        body.Should().Contain("AI assistant");
        body.Should().Contain("/Admin/Content/Assets?path=posts%2F2026%2Fhello-preview%2Findex.md&asset=assets%2Fcover.jpg");
    }

    [Fact]
    public async Task ContentAssetEndpoint_ServesDraftAndSavedAssetsForEditorPreview()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        string draftId;
        string savedPath;
        using (var scope = factory.Services.CreateScope())
        {
            var services = scope.ServiceProvider;
            var drafts = services.GetRequiredService<EditorDraftService>();
            var editor = services.GetRequiredService<ContentEditingService>();
            var assets = services.GetRequiredService<ContentAssetService>();
            var draft = await drafts.CreateAsync(ContentKind.Post);
            draftId = draft.DraftId;
            await assets.UploadDraftAssetAsync(draftId, new MemoryStream([1, 2, 3]), "pasted.png", "image/png");

            var pageDraft = await drafts.CreateAsync(ContentKind.Page);
            var saved = await editor.CreateFromDraftAsync(
                ContentKind.Page,
                "title: Asset Page\nslug: asset-page\nstatus: draft",
                "Body\n",
                pageDraft.AssetsDirectory);
            savedPath = saved.RelativePath;
            await assets.UploadContentAssetAsync(savedPath, new MemoryStream([4, 5, 6]), "saved.webp", "image/webp");
        }

        var draftResponse = await client.GetAsync(
            "/Admin/Content/Assets?draft=" +
            Uri.EscapeDataString(draftId) +
            "&asset=assets%2Fpasted.png");
        var savedResponse = await client.GetAsync(
            "/Admin/Content/Assets?path=" +
            Uri.EscapeDataString(savedPath) +
            "&asset=assets%2Fsaved.webp");

        draftResponse.EnsureSuccessStatusCode();
        draftResponse.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        (await draftResponse.Content.ReadAsByteArrayAsync()).Should().Equal([1, 2, 3]);
        savedResponse.EnsureSuccessStatusCode();
        savedResponse.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        (await savedResponse.Content.ReadAsByteArrayAsync()).Should().Equal([4, 5, 6]);
    }

    [Fact]
    public async Task EditorPage_RendersArchivedContentActions()
    {
        var postDir = Path.Combine(_factory.DataRoot, "workspace", "posts", "2026", "old-post");
        Directory.CreateDirectory(postDir);
        await File.WriteAllTextAsync(
            Path.Combine(postDir, "index.md"),
            "---\ntitle: Old Post\nslug: old-post\nstatus: archived\n---\nArchived body.\n");
        using var client = await _factory.CreateAdminClientAsync();

        var response = await client.GetAsync("/Admin/Content/Edit?path=posts%2F2026%2Fold-post%2Findex.md");

        response.EnsureSuccessStatusCode();
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        body.Should().Contain("Archived");
        body.Should().Contain("Update");
        body.Should().Contain("Delete permanently");
        body.Should().NotContain("Withdraw");
        body.Should().NotContain("value=\"Archived\"");
    }

    private static int CountOccurrences(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>写入一个首个配置分组就是本地化字段的 Theme，方便 HTTP prerender 直接验证 placeholder。</summary>
    private static async Task WriteLocalizedPlaceholderThemeAsync(string dataRoot, string id)
    {
        var root = Path.Combine(dataRoot, "themes", id);
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "theme.json"),
            $$"""
            {
              "id": "{{id}}",
              "name": "Localized Placeholder Theme",
              "version": "1.0.0",
              "contractVersion": "1.0",
              "runner": {
                "kind": "fluid-static",
                "entry": "fluid"
              },
              "i18n": {
                "supportedLanguages": ["en-US", "zh-CN"],
                "defaultLanguage": "en-US",
                "keys": [
                  {
                    "key": "theme.{{id}}.footer",
                    "title": "Footer text",
                    "defaultValues": {
                      "en-US": "Built for tests.",
                      "zh-CN": "测试默认页脚。"
                    }
                  }
                ]
              }
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(root, "config-schema.json"),
            """
            {
              "groups": [
                {
                  "id": "home",
                  "title": "首页",
                  "fields": [
                    {
                      "key": "home.title",
                      "type": "localizedText",
                      "title": "首页标题",
                      "default": {
                        "en-US": "English title",
                        "zh-CN": "默认标题"
                      }
                    },
                    {
                      "key": "home.tags",
                      "type": "localizedTextList",
                      "title": "首页标签",
                      "default": {
                        "en-US": ["Alpha", "Beta"],
                        "zh-CN": ["甲", "乙"]
                      }
                    }
                  ]
                }
              ]
            }
            """);
    }
}
