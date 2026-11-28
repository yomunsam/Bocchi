using System.IO.Compression;

using Bocchi.ContentModel;
using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Data.State;
using Bocchi.HomeServer.Maintenance;
using Bocchi.HomeServer.Services;
using Bocchi.HomeServer.Services.Git;
using Bocchi.Workspace;
using Bocchi.Workspace.Content;
using Bocchi.Workspace.Content.Loaders;
using Bocchi.Workspace.Exceptions;
using Bocchi.Workspace.Git;
using Bocchi.Workspace.Scanning;

using LibGit2Sharp;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bocchi.HomeServer.Tests;

/// <summary>用真实裸仓库和 SQLite 验证 Git 同步、索引和失败恢复。</summary>
public sealed class ContentWorkspaceRemoteServiceTests
{
    private static readonly ContentRepositoryAuthor Author = new("Bocchi Test", "test@example.com");
    private static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("99")]
    [InlineData("abc")]
    public async Task Import_InvalidVersion_RestoresLocalWorkspaceAndProjections(string version)
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: false);
        Write(remote.Workspace.SiteSettingsFile, $"title: Rejected\nformatVersion: {version}\n");
        AddPost(remote.Workspace, "remote-post");
        await remote.PushAsync();
        var record = await harness.SaveRemoteAsync(remote);
        var originalSite = File.ReadAllBytes(harness.Workspace.SiteSettingsFile);
        var originalHead = await harness.Repository.GetStatusAsync(TestCancellation);
        var ignored = Path.Combine(harness.Workspace.Root, ".DS_Store");
        Write(ignored, "local-only");

        var import = () => harness.Service.ImportExistingAsync(record.Id, TestCancellation);
        await import.Should().ThrowAsync<InvalidOperationException>().WithMessage("*formatVersion*");

        File.ReadAllBytes(harness.Workspace.SiteSettingsFile).Should().Equal(originalSite);
        File.ReadAllText(ignored).Should().Be("local-only");
        (await harness.Repository.GetStatusAsync(TestCancellation)).Should().Be(originalHead);
        await harness.AssertProjectionsAsync("Local site", "en-US", "local-category", "local-post");
        AssertSyncCacheClean(harness);
        (await harness.ReadRemoteAsync()).LastSyncStatus.Should().Be("failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_ValidWorkspace_ReplacesOldSettingsAndIndex(bool remoteHasSettings)
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: false);
        Write(remote.Workspace.SiteSettingsFile, "formatVersion: 1\ntitle: Imported site\nlanguage: ja-JP\n");
        if (remoteHasSettings)
        {
            Write(remote.Workspace.LocalizationFile, "primaryLanguage: ja-JP\nenabledLanguages: []\n");
            WriteCategories(remote.Workspace, "remote-category");
        }

        AddPost(remote.Workspace, "remote-post");
        var remoteHead = await remote.PushAsync();
        var record = await harness.SaveRemoteAsync(remote);
        var before = File.ReadAllBytes(harness.Workspace.SiteSettingsFile);

        var result = await harness.Service.ImportExistingAsync(record.Id, TestCancellation);

        result.Status.Should().Be("succeeded");
        result.CommitSha.Should().Be(remoteHead);
        var backup = Directory.GetDirectories(Path.Combine(harness.Layout.BackupsDirectory, "workspace-import")).Should()
            .ContainSingle().Which;
        File.ReadAllBytes(Path.Combine(backup, "site", "site.yaml")).Should().Equal(before);
        Repository.IsValid(backup).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(harness.Layout.StateDirectory, "*workspace-import*").Should().BeEmpty();
        await harness.AssertProjectionsAsync("Imported site", "ja-JP", remoteHasSettings ? "remote-category" : null, "remote-post");
        File.ReadAllText(harness.Workspace.LocalizationFile).Should().NotContain("en-US");
        File.ReadAllText(harness.Workspace.CategoriesFile).Should().NotContain("local-category");
        (await harness.ReadRemoteAsync()).LastSyncStatus.Should().Be("succeeded");
    }

    [Fact]
    public async Task Pull_ValidWorkspace_IndexesNewContentAndRemovesDeletedContent()
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: true);
        Directory.Delete(Path.Combine(remote.Workspace.PostsDirectory, "2026", "local-post"), recursive: true);
        Write(remote.Workspace.SiteSettingsFile, "formatVersion: 1\ntitle: Pulled site\nlanguage: en-US\n");
        Write(remote.Workspace.LocalizationFile, "primaryLanguage: ja-JP\nenabledLanguages: []\n");
        WriteCategories(remote.Workspace, "new-category");
        AddPost(remote.Workspace, "new-post");
        var remoteHead = await remote.PushAsync();
        var record = await harness.SaveRemoteAsync(remote);
        var originalSite = File.ReadAllBytes(harness.Workspace.SiteSettingsFile);
        var repository = new BeforePullRepository(harness.Repository, () =>
        {
            var checkpoint = FindPullCheckpoint(harness);
            File.ReadAllBytes(new WorkspaceLayout(checkpoint).SiteSettingsFile).Should().Equal(originalSite);
            AssertBackupAndRestoreExcludeCheckpoint(harness, originalSite);
        });

        var result = await harness.CreateService(repository).PullFastForwardAsync(record.Id, TestCancellation);

        result.CommitSha.Should().Be(remoteHead);
        await harness.AssertProjectionsAsync("Pulled site", "ja-JP", "new-category", "new-post");
        AssertSyncCacheClean(harness);
        (await harness.ReadRemoteAsync()).LastSyncStatus.Should().Be("succeeded");
    }

    [Theory]
    [InlineData("99")]
    [InlineData("[1]")]
    public async Task Pull_InvalidVersion_RestoresHeadAndFiles(string version)
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: true);
        var originalHead = await harness.Repository.GetStatusAsync(TestCancellation);
        var originalSite = File.ReadAllBytes(harness.Workspace.SiteSettingsFile);
        var ignored = Path.Combine(harness.Workspace.Root, ".DS_Store");
        Write(ignored, "ignored contents");
        Write(remote.Workspace.SiteSettingsFile, $"title: Rejected\nformatVersion: {version}\n");
        AddPost(remote.Workspace, "remote-post");
        await remote.PushAsync();
        var record = await harness.SaveRemoteAsync(remote);
        var repository = new BeforePullRepository(harness.Repository, () => FindPullCheckpoint(harness));
        var service = harness.CreateService(repository);

        var pull = () => service.PullFastForwardAsync(record.Id, TestCancellation);
        await pull.Should().ThrowAsync<InvalidOperationException>().WithMessage("*formatVersion*");

        (await harness.Repository.GetStatusAsync(TestCancellation)).Should().Be(originalHead);
        File.ReadAllBytes(harness.Workspace.SiteSettingsFile).Should().Equal(originalSite);
        File.ReadAllText(ignored).Should().Be("ignored contents");
        Directory.Exists(Path.Combine(harness.Workspace.PostsDirectory, "2026", "remote-post")).Should().BeFalse();
        await harness.AssertProjectionsAsync("Local site", "en-US", "local-category", "local-post");
        AssertSyncCacheClean(harness);
        (await harness.ReadRemoteAsync()).LastSyncStatus.Should().Be("failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceSync_ScanFailsAfterWriting_RestoresFilesAndExactIndex(bool importing)
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: !importing);
        Write(remote.Workspace.SiteSettingsFile, "formatVersion: 1\ntitle: Remote project\nlanguage: ja-JP\n");
        Write(remote.Workspace.LocalizationFile, "primaryLanguage: ja-JP\nenabledLanguages: []\n");
        WriteCategories(remote.Workspace, "new-category");
        AddPost(remote.Workspace, "fail-during-scan");
        await remote.PushAsync();
        var record = await harness.SaveRemoteAsync(remote);
        var originalHead = await harness.Repository.GetStatusAsync(TestCancellation);
        var originalSite = File.ReadAllBytes(harness.Workspace.SiteSettingsFile);
        var originalLocale = File.ReadAllBytes(harness.Workspace.LocalizationFile);
        var originalCategories = File.ReadAllBytes(harness.Workspace.CategoriesFile);
        var filesBefore = await harness.Db.ContentFiles.AsNoTracking().ToListAsync(TestCancellation);
        var itemsBefore = await harness.Db.ContentItems.AsNoTracking().ToListAsync(TestCancellation);
        await harness.Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_test_post BEFORE INSERT ON ContentItems
            WHEN NEW.Slug = 'fail-during-scan'
            BEGIN
              SELECT RAISE(ABORT, '测试：扫描中断');
            END;
            """, TestCancellation);

        Func<Task> sync = importing
            ? () => harness.Service.ImportExistingAsync(record.Id, TestCancellation)
            : () => harness.Service.PullFastForwardAsync(record.Id, TestCancellation);
        await sync.Should().ThrowAsync<DbUpdateException>();

        (await harness.Repository.GetStatusAsync(TestCancellation)).Should().Be(originalHead);
        File.ReadAllBytes(harness.Workspace.SiteSettingsFile).Should().Equal(originalSite);
        File.ReadAllBytes(harness.Workspace.LocalizationFile).Should().Equal(originalLocale);
        File.ReadAllBytes(harness.Workspace.CategoriesFile).Should().Equal(originalCategories);
        (await harness.Db.ContentFiles.AsNoTracking().ToListAsync(TestCancellation)).Should().BeEquivalentTo(filesBefore);
        (await harness.Db.ContentItems.AsNoTracking().ToListAsync(TestCancellation)).Should().BeEquivalentTo(itemsBefore);
        await harness.AssertProjectionsAsync("Local site", "en-US", "local-category", "local-post");
        AssertSyncCacheClean(harness);
        (await harness.ReadRemoteAsync()).LastSyncStatus.Should().Be("failed");
    }

    [Fact]
    public async Task Pull_WhenSecondCleanCheckFails_PreservesNewLocalEditAndCachedCheckpoint()
    {
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: true);
        var originalHead = (await harness.Repository.GetStatusAsync(TestCancellation)).HeadCommitSha;
        var edit = Path.Combine(harness.Workspace.Root, "local-unsaved.txt");
        var repository = new BeforePullRepository(harness.Repository, () =>
        {
            FindPullCheckpoint(harness);
            Write(edit, "new local edit");
        });
        var service = harness.CreateService(repository);
        var record = await harness.SaveRemoteAsync(remote);

        var pull = () => service.PullFastForwardAsync(record.Id, TestCancellation);
        await pull.Should().ThrowAsync<ContentGitException>().WithMessage("*未提交修改*");

        File.ReadAllText(edit).Should().Be("new local edit");
        var checkpoint = FindPullCheckpoint(harness);
        using var savedRepository = new Repository(checkpoint);
        savedRepository.Head.Tip.Sha.Should().Be(originalHead);
        File.Exists(Path.Combine(checkpoint, Path.GetFileName(edit))).Should().BeFalse();
        await harness.AssertProjectionsAsync("Local site", "en-US", "local-category", "local-post");
        var status = await harness.ReadRemoteAsync();
        status.LastSyncStatus.Should().Be("failed");
        status.LastSyncMessage.Should().Contain(checkpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pull_CredentialInException_IsRedactedFromStatusAndCaller(bool inInnerException)
    {
        const string token = "synthetic-github-token";
        await using var harness = await Harness.CreateAsync();
        using var remote = harness.CreateRemote(fromLocal: true);
        var connection = await harness.Connections.SaveAsync(new GitProviderConnectionSaveInput(
            null, GitProviderKeys.GitHub, "https://github.com", "test", "repo",
            new GitHubOAuthCredential { AccessToken = token }.ToJson()), TestCancellation);
        var record = await harness.SaveRemoteAsync(remote, connection.Id);
        var repository = new BeforePullRepository(harness.Repository, () =>
        {
            var message = $"Clone transport token = {token}";
            throw inInnerException
                ? new ContentGitException("拉取失败。", new InvalidOperationException(message))
                : new ContentGitException(message);
        });

        var pull = () => harness.CreateService(repository).PullFastForwardAsync(record.Id, TestCancellation);
        var failure = await pull.Should().ThrowAsync<ContentGitException>();

        failure.Which.ToString().Should().NotContain(token);
        var stored = await harness.ReadRemoteAsync();
        stored.LastSyncStatus.Should().Be("failed");
        stored.LastSyncMessage.Should().NotContain(token);
        if (!inInnerException)
        {
            stored.LastSyncMessage.Should().Contain("[redacted]");
        }
    }

    private static void AddPost(WorkspaceLayout workspace, string slug)
        => Write(Path.Combine(workspace.PostsDirectory, "2026", slug, "index.md"), $"""
            ---
            title: {slug}
            slug: {slug}
            publishedAt: 2026-06-20
            ---
            Example
            """);

    private static void WriteCategories(WorkspaceLayout workspace, string slug)
        => Write(workspace.CategoriesFile, $"""
            trees:
              - scope: Post
                roots:
                  - id: {slug}
                    name: {slug}
                    slug: {slug}
                    children: []
              - scope: Work
                roots: []
            """);

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string FindPullCheckpoint(Harness harness)
    {
        AssertNoTopLevelSyncEntries(harness);
        var checkpoint = Directory.EnumerateFileSystemEntries(harness.SyncCache).Should().ContainSingle().Which;
        Path.GetFileName(checkpoint).Should().StartWith("pull-");
        Repository.IsValid(checkpoint).Should().BeTrue();
        return checkpoint;
    }

    private static void AssertSyncCacheClean(Harness harness)
    {
        AssertNoTopLevelSyncEntries(harness);
        Directory.EnumerateFileSystemEntries(harness.SyncCache).Should().BeEmpty();
    }

    private static void AssertNoTopLevelSyncEntries(Harness harness)
        => Directory.EnumerateFileSystemEntries(harness.Layout.DataRoot, ".workspace-*").Should().BeEmpty();

    private static void AssertBackupAndRestoreExcludeCheckpoint(Harness harness, byte[] originalSite)
    {
        var backupPath = new DataBackupService(harness.Layout, TimeProvider.System).CreateBackup();
        using (var zip = ZipFile.OpenRead(backupPath))
        {
            zip.GetEntry("workspace/site/site.yaml").Should().NotBeNull();
            zip.Entries.Should().NotContain(entry =>
                entry.FullName.StartsWith("cache/", StringComparison.Ordinal)
                || entry.FullName.StartsWith(".workspace-", StringComparison.Ordinal));
        }

        var restored = new BocchiDataLayout(Path.Combine(harness.Layout.BackupsDirectory, "restored"));
        var restoredSyncCache = Path.Combine(restored.CacheDirectory, "workspace-sync");
        Write(Path.Combine(restoredSyncCache, "pull-stale", "marker.txt"), "stale checkpoint");
        new DataBackupService(restored, TimeProvider.System).Restore(backupPath, force: false).Should().BeNull();
        File.ReadAllBytes(restored.Workspace.SiteSettingsFile).Should().Equal(originalSite);
        Directory.Exists(restoredSyncCache).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(restored.DataRoot, ".workspace-*").Should().BeEmpty();
    }

    /// <summary>封装临时 SQLite、真实工作区和实际扫描器。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly StateTestDatabase _temp;
        private readonly SiteProfileSettingsService _site;
        private readonly LocalizationSettingsService _localization;
        private readonly CategoryTreeService _categories;
        private readonly ContentScanner _scanner;

        private Harness(StateTestDatabase temp)
        {
            _temp = temp;
            Db = temp.CreateDbContext();
            Repository = new LibGit2ContentRepository(Workspace);
            Connections = new GitProviderConnectionService(Db, new EphemeralDataProtectionProvider(), TimeProvider.System);
            _site = new SiteProfileSettingsService(Db, Layout, TimeProvider.System, NullLogger<SiteProfileSettingsService>.Instance);
            _localization = new LocalizationSettingsService(Db, Layout, _site, TimeProvider.System, NullLogger<LocalizationSettingsService>.Instance);
            _categories = new CategoryTreeService(Db, Layout, TimeProvider.System, NullLogger<CategoryTreeService>.Instance);
            var markdown = new MarkdownPipeline();
            _scanner = new ContentScanner(Layout, new ContentStateStore(temp, TimeProvider.System), Repository,
                new PostLoader(markdown), new PageLoader(markdown), new WorkLoader(markdown), new NoteLoader(markdown),
                TimeProvider.System, NullLogger<ContentScanner>.Instance);
            Service = CreateService(Repository);
        }

        public BocchiDbContext Db { get; }
        public BocchiDataLayout Layout => _temp.Layout;
        public string SyncCache => Path.Combine(Layout.CacheDirectory, "workspace-sync");
        public WorkspaceLayout Workspace => Layout.Workspace;
        public IContentRepository Repository { get; }
        public ContentWorkspaceRemoteService Service { get; }
        public GitProviderConnectionService Connections { get; }

        public ContentWorkspaceRemoteService CreateService(IContentRepository repository)
            => new(Db, repository, Layout, Connections, _site, _localization, _categories, _scanner, TimeProvider.System);

        public static async Task<Harness> CreateAsync()
        {
            var temp = await StateTestDatabase.CreateAsync();
            var harness = new Harness(temp);
            await new BocchiDataInitializer(harness.Layout).InitializeAsync(TestCancellation);
            Write(harness.Workspace.SiteSettingsFile, "formatVersion: 1\ntitle: Local site\nlanguage: en-US\n");
            WriteCategories(harness.Workspace, "local-category");
            AddPost(harness.Workspace, "local-post");
            await harness._site.EnsureAsync(TestCancellation);
            await harness._localization.SaveAsync("en-US", ["en-US", "fr-FR"], [], TestCancellation);
            await harness._categories.EnsureAsync(TestCancellation);
            await harness.Repository.InitializeAsync(TestCancellation);
            await harness.Repository.CommitAllAsync("local baseline", Author, TestCancellation);
            await harness._scanner.ScanAsync(TestCancellation);
            return harness;
        }

        public async Task AssertProjectionsAsync(string title, string language, string? category, string post)
        {
            await using var fresh = _temp.CreateDbContext();
            var site = await fresh.SiteProfileSettings.SingleAsync(TestCancellation);
            site.SiteName.Should().Be(title);
            site.Language.Should().Be(language);
            var localization = await fresh.LocalizationSettings.SingleAsync(TestCancellation);
            localization.PrimaryLanguage.Should().Be(language);
            if (language == "ja-JP")
            {
                localization.EnabledLanguagesJson.Should().Contain("ja-JP").And.NotContain("fr-FR");
            }

            var tree = await fresh.CategoryTrees.SingleAsync(x => x.Scope == "Post", TestCancellation);
            if (category is null)
            {
                tree.TreeJson.Should().Be("[]");
            }
            else
            {
                tree.TreeJson.Should().Contain(category);
            }

            var posts = await fresh.ContentItems.Where(x => x.Kind == ContentKind.Post).ToListAsync(TestCancellation);
            var item = posts.Should().ContainSingle().Which;
            item.Slug.Should().Be(post);
            item.Language.Should().Be(language);
            var postsFiles = await fresh.ContentFiles.Where(x => x.Kind == ContentKind.Post).ToListAsync(TestCancellation);
            postsFiles.Should().ContainSingle().Which.RelativePath.Should().Be($"posts/2026/{post}/index.md");
        }

        public TestRemote CreateRemote(bool fromLocal) => new(Layout, fromLocal ? Workspace.Root : null);

        public Task<ContentWorkspaceRemoteRecord> SaveRemoteAsync(TestRemote remote, int? connectionId = null)
            => Service.SaveAsync(new ContentWorkspaceRemoteSaveInput(null, "origin", remote.Path, "main", connectionId), TestCancellation);

        public Task<ContentWorkspaceRemoteRecord> ReadRemoteAsync()
            => Db.ContentWorkspaceRemotes.AsNoTracking().SingleAsync(TestCancellation);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            _temp.Dispose();
        }
    }

    /// <summary>独立裸仓库及写入远端变更的工作副本。</summary>
    private sealed class TestRemote : IDisposable
    {
        private readonly Repository _source;
        private readonly IContentRepository _repository;

        public TestRemote(BocchiDataLayout layout, string? local)
        {
            Path = System.IO.Path.Combine(layout.DataRoot, "remote.git");
            var sourcePath = System.IO.Path.Combine(layout.DataRoot, "remote-source");
            Repository.Init(Path, isBare: true);
            if (local is null)
            {
                Repository.Init(sourcePath);
            }
            else
            {
                Repository.Clone(local, sourcePath);
            }

            Workspace = new WorkspaceLayout(sourcePath);
            _source = new Repository(sourcePath);
            _repository = new LibGit2ContentRepository(Workspace);
        }

        public string Path { get; }
        public WorkspaceLayout Workspace { get; }

        public async Task<string?> PushAsync()
        {
            await _repository.CommitAllAsync("remote changes", Author, TestCancellation);
            var remote = _source.Network.Remotes["upstream"] ?? _source.Network.Remotes.Add("upstream", Path);
            _source.Network.Push(remote, $"{_source.Head.CanonicalName}:refs/heads/main");
            return _source.Head.Tip.Sha;
        }

        public void Dispose() => _source.Dispose();
    }

    /// <summary>在检查点建立后、拉取开始前注入事件，其余操作委托给真实 Git 仓库。</summary>
    private sealed class BeforePullRepository(IContentRepository repository, Action beforePull) : IContentRepository
    {
        public bool IsRepository => repository.IsRepository;
        public Task InitializeAsync(CancellationToken ct) => repository.InitializeAsync(ct);
        public Task<ContentRepositoryStatus> GetStatusAsync(CancellationToken ct) => repository.GetStatusAsync(ct);
        public Task<string?> CommitAllAsync(string message, ContentRepositoryAuthor author, CancellationToken ct) =>
            repository.CommitAllAsync(message, author, ct);
        public Task ConfigureRemoteAsync(ContentRemoteSettings settings, CancellationToken ct) =>
            repository.ConfigureRemoteAsync(settings, ct);
        public Task<ContentRemoteOperationResult> PushAsync(ContentRemoteSettings settings, ContentRemoteCredential? credential, CancellationToken ct) =>
            repository.PushAsync(settings, credential, ct);
        public Task<ContentRemoteOperationResult> CloneIntoEmptyWorkspaceAsync(ContentRemoteSettings settings, ContentRemoteCredential? credential, CancellationToken ct) =>
            repository.CloneIntoEmptyWorkspaceAsync(settings, credential, ct);

        public Task<ContentRemoteOperationResult> PullFastForwardAsync(ContentRemoteSettings settings, ContentRemoteCredential? credential, CancellationToken ct)
        {
            beforePull();
            return repository.PullFastForwardAsync(settings, credential, ct);
        }
    }
}
