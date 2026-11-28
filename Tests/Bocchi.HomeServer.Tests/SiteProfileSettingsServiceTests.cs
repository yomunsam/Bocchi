using Bocchi.HomeServer.Services;
using Bocchi.Workspace;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bocchi.HomeServer.Tests;

/// <summary>workspace site.yaml 权威：启动灌库、禁止默认值盖文件、过新 formatVersion 拒绝写入。</summary>
public sealed class SiteProfileSettingsServiceTests : IClassFixture<IsolatedDataRootWebApplicationFactory>
{
    private readonly IsolatedDataRootWebApplicationFactory _factory;

    public SiteProfileSettingsServiceTests(IsolatedDataRootWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ExtendedSettings_MergeWithConcurrentBasicSaveAndRoundTripThroughLoader()
    {
        using var temp = await StateTestDatabase.CreateAsync();
        await new BocchiDataInitializer(temp.Layout).InitializeAsync();
        await using var db = temp.CreateDbContext();
        var service = new SiteProfileSettingsService(db, temp.Layout, TimeProvider.System, NullLogger<SiteProfileSettingsService>.Instance);
        var path = temp.Layout.Workspace.SiteSettingsFile;
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, """
            formatVersion: 1
            title: Before
            customFlag: true
            author:
              customAuthorKey: preserved
            robots:
              customRobotsKey: preserved
            social:
              - platform: web
                url: https://old.example/
                customSocialKey: preserved
            """, ct);
        var update = new SiteExtendedSettings
        {
            AuthorName = "A", AuthorBio = "Bio", AuthorEmail = "a@example.org", AuthorAvatar = "/avatar.png",
            Social = [new("web", "https://example.org"), new("email", "mailto:a@example.org")],
            EnableRss = false, EnableSearch = false, EnableSitemap = false, FeedItemCount = 12,
            RobotsAllow = ["/public"], RobotsDisallow = ["/private"],
        };
        await Task.WhenAll(service.SaveExtendedSettingsAsync(update, ct), service.SaveAsync(new SiteProfileSettingsUpdate
        {
            SiteName = "After", PublicBaseUrl = "https://example.org",
        }, ct));
        (await service.GetExtendedSettingsAsync(ct)).Should().BeEquivalentTo(update);
        var yaml = await File.ReadAllTextAsync(path, ct);
        yaml.Should().Contain("customFlag: true").And.Contain("customAuthorKey: preserved")
            .And.Contain("customRobotsKey: preserved").And.Contain("customSocialKey: preserved");
        var parsed = Bocchi.Workspace.Content.Loaders.SiteSettingsLoader.Load(
            new Bocchi.Workspace.Content.ContentLocation(temp.Layout.WorkspaceRoot, "site/site.yaml"), yaml, null, null);
        parsed.Errors.Should().BeEmpty();
        var site = parsed.Document!;
        site.Title.Should().Be("After");
        site.Author!.Name.Should().Be(update.AuthorName);
        site.Author.Email.Should().Be(update.AuthorEmail);
        site.Author.Bio.Should().Be(update.AuthorBio);
        site.Author.Avatar!.Path.Should().Be(update.AuthorAvatar);
        site.Social.Should().Equal(update.Social);
        site.FeedItemCount.Should().Be(12);
        site.EnableRss.Should().BeFalse();
        site.EnableSearch.Should().BeFalse();
        site.EnableSitemap.Should().BeFalse();
        site.Robots.Allow.Should().Equal("/public");
        site.Robots.Disallow.Should().Equal("/private");
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        await service.SaveExtendedSettingsAsync(update, ct);
        File.GetLastWriteTimeUtc(path).Should().Be(DateTime.UnixEpoch);
    }

    [Theory]
    [InlineData("ftp://bad", 20, "1", null)]
    [InlineData("javascript:alert(1)", 20, "1", null)]
    [InlineData("https://example.org", 0, "1", null)]
    [InlineData("https://example.org", 201, "1", null)]
    [InlineData("https://example.org", 20, "99", null)]
    [InlineData("https://example.org", 20, "1", "javascript:alert(1)")]
    public async Task ExtendedSettings_RejectInvalidInputWithoutChangingDisk(string url, int count, string version, string? avatar)
    {
        using var temp = await StateTestDatabase.CreateAsync();
        await new BocchiDataInitializer(temp.Layout).InitializeAsync();
        await using var db = temp.CreateDbContext();
        var service = new SiteProfileSettingsService(db, temp.Layout, TimeProvider.System, NullLogger<SiteProfileSettingsService>.Instance);
        var path = temp.Layout.Workspace.SiteSettingsFile;
        var ct = TestContext.Current.CancellationToken;
        var bytes = System.Text.Encoding.UTF8.GetBytes($"formatVersion: {version}\ntitle: Original\n");
        await File.WriteAllBytesAsync(path, bytes, ct);
        var save = () => service.SaveExtendedSettingsAsync(new SiteExtendedSettings
            { Social = [new("test", url)], FeedItemCount = count, AuthorAvatar = avatar }, ct);
        await save.Should().ThrowAsync<Exception>();
        (await File.ReadAllBytesAsync(path, ct)).Should().Equal(bytes);
    }

    [Fact]
    public async Task EnsureAsync_ImportsExistingWorkspaceSiteYamlIntoDb()
    {
        var siteYaml = Path.Combine(_factory.DataRoot, "workspace", "site", "site.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(siteYaml)!);
        await File.WriteAllTextAsync(siteYaml, """
            formatVersion: 1
            title: Restored Site
            defaultTitle: Restored Title
            description: From workspace
            language: en-US
            timeZone: Asia/Singapore
            baseUrl: https://restored.example/
            copyright: Copyright © 2026 Restored.
            defaultThemeId: bocchi-mono
            """);

        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SiteProfileSettingsService>();
        await service.EnsureAsync();

        var settings = await service.GetAsync();
        settings.SiteName.Should().Be("Restored Site");
        settings.DefaultTitle.Should().Be("Restored Title");
        settings.Description.Should().Be("From workspace");
        settings.Language.Should().Be("en-US");
        settings.TimeZone.Should().Be("Asia/Singapore");
        settings.PublicBaseUrl.Should().Be("https://restored.example/");

        var onDisk = await File.ReadAllTextAsync(siteYaml);
        onDisk.Should().Contain("title: Restored Site");
        onDisk.Should().NotContain("title: Bocchi");
    }

    [Fact]
    public async Task ReloadFromWorkspaceIfValidAsync_RefreshesEditedYamlOnlyOnce()
    {
        using var temp = await StateTestDatabase.CreateAsync();
        await new BocchiDataInitializer(temp.Layout).InitializeAsync();
        await using var db = temp.CreateDbContext();
        var service = new SiteProfileSettingsService(db, temp.Layout, TimeProvider.System,
            NullLogger<SiteProfileSettingsService>.Instance);
        await service.EnsureAsync();
        const string edited = "formatVersion: 1\ntitle: External name\nlanguage: ja-JP\n";
        await File.WriteAllTextAsync(temp.Layout.Workspace.SiteSettingsFile, edited);

        await service.ReloadFromWorkspaceIfValidAsync();
        var after = await db.SiteProfileSettings.AsNoTracking().SingleAsync();
        after.SiteName.Should().Be("External name");
        after.Language.Should().Be("ja-JP");
        (await File.ReadAllTextAsync(temp.Layout.Workspace.SiteSettingsFile)).Should().Be(edited);

        await service.ReloadFromWorkspaceIfValidAsync();
        (await db.SiteProfileSettings.AsNoTracking().SingleAsync()).UpdatedAt.Should().Be(after.UpdatedAt);
    }

    [Theory]
    [InlineData("title: Pending\nformatVersion: abc\n")]
    [InlineData("title: Pending\nformatVersion: 0\n")]
    [InlineData("title: Pending\nformatVersion: 99\n")]
    [InlineData("title: Pending\nformatVersion: [\n")]
    public async Task ReloadAndEnsure_InvalidSite_LeavesOriginalYamlAndProjection(string yaml)
    {
        using var temp = await StateTestDatabase.CreateAsync();
        await new BocchiDataInitializer(temp.Layout).InitializeAsync();
        await using var db = temp.CreateDbContext();
        var service = new SiteProfileSettingsService(db, temp.Layout, TimeProvider.System,
            NullLogger<SiteProfileSettingsService>.Instance);
        await service.EnsureAsync();
        var before = await db.SiteProfileSettings.AsNoTracking().SingleAsync();
        await File.WriteAllTextAsync(temp.Layout.Workspace.SiteSettingsFile, yaml);

        var reload = () => service.ReloadFromWorkspaceIfValidAsync();
        var ensure = () => service.EnsureAsync();
        await reload.Should().ThrowAsync<InvalidOperationException>();
        await ensure.Should().ThrowAsync<InvalidOperationException>();

        (await File.ReadAllTextAsync(temp.Layout.Workspace.SiteSettingsFile)).Should().Be(yaml);
        (await db.SiteProfileSettings.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task SaveAsync_WritesFormatVersionAndWorkspaceFirst()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SiteProfileSettingsService>();
        await service.SaveAsync(new SiteProfileSettingsUpdate
        {
            SiteName = "Saved Site",
            DefaultTitle = "Saved Title",
            Language = "zh-CN",
            TimeZone = "Asia/Shanghai",
            PublicBaseUrl = "https://saved.example/",
            CopyrightNotice = "Copyright © 2026 Saved.",
            DefaultThemeId = "bocchi-mono",
        });

        var siteYaml = Path.Combine(_factory.DataRoot, "workspace", "site", "site.yaml");
        var onDisk = await File.ReadAllTextAsync(siteYaml);
        onDisk.Should().Contain("formatVersion:");
        onDisk.Should().Contain("title: Saved Site");
        onDisk.Should().Contain("baseUrl: https://saved.example/");
    }

    [Fact]
    public async Task SaveAsync_NewerFormatVersion_RefusesWithoutChangingFileOrDb()
    {
        await using var factory = new IsolatedDataRootWebApplicationFactory();
        _ = factory.Services;
        var siteYaml = Path.Combine(factory.DataRoot, "workspace", "site", "site.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(siteYaml)!);
        const string newer = """
            formatVersion: 99
            title: Future Site
            defaultTitle: Future
            language: en-US
            timeZone: UTC
            baseUrl: https://future.example/
            copyright: Copyright © 2099 Future.
            defaultThemeId: bocchi-mono
            """;
        await File.WriteAllTextAsync(siteYaml, newer);

        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SiteProfileSettingsService>();
        var before = await service.GetAsync();
        var beforeName = before.SiteName;

        var act = async () => await service.SaveAsync(new SiteProfileSettingsUpdate
        {
            SiteName = "Should Not Save",
            DefaultTitle = "Nope",
            Language = "zh-CN",
            TimeZone = "Asia/Shanghai",
            PublicBaseUrl = "https://nope.example/",
            CopyrightNotice = "Nope",
            DefaultThemeId = "bocchi-mono",
        });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*formatVersion=99*");

        var onDisk = await File.ReadAllTextAsync(siteYaml);
        onDisk.Should().Be(newer);
        onDisk.Should().Contain("formatVersion: 99");
        onDisk.Should().NotContain("Should Not Save");

        var after = await service.GetAsync();
        after.SiteName.Should().Be(beforeName);
        after.SiteName.Should().NotBe("Should Not Save");
    }

    [Fact]
    public async Task EnsureAsync_NewerFormatVersion_RefusesImportAndLeavesFile()
    {
        // 独立 DataRoot，避免污染同 fixture 的其他用例。
        await using var factory = new IsolatedDataRootWebApplicationFactory();
        _ = factory.Services; // 触发宿主构建
        var siteYaml = Path.Combine(factory.DataRoot, "workspace", "site", "site.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(siteYaml)!);
        const string newer = """
            formatVersion: 99
            title: Future Import
            defaultTitle: Future Import
            language: ja-JP
            timeZone: Asia/Tokyo
            baseUrl: https://future-import.example/
            copyright: Copyright © 2099 Future.
            defaultThemeId: bocchi-mono
            """;
        await File.WriteAllTextAsync(siteYaml, newer);

        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SiteProfileSettingsService>();

        var act = async () => await service.EnsureAsync();
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*formatVersion=99*");

        var onDisk = await File.ReadAllTextAsync(siteYaml);
        onDisk.Should().Be(newer);
        onDisk.Should().Contain("formatVersion: 99");

        var settings = await service.GetAsync();
        settings.SiteName.Should().NotBe("Future Import");
    }
}
