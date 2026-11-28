using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Data.State;
using Bocchi.HomeServer.Services.Publishing;
using Bocchi.Workspace;
using Bocchi.Workspace.Exceptions;
using Bocchi.Workspace.Git;
using Bocchi.Workspace.Scanning;

using Microsoft.EntityFrameworkCore;

namespace Bocchi.HomeServer.Services.Git;

/// <summary>
/// 内容 workspace remote 服务。它把数据库中的 remote 配置与 LibGit2 操作串起来，
/// 并负责 Git 同步后的设置和扫描索引刷新。
/// </summary>
public sealed class ContentWorkspaceRemoteService
{
    // 各后台请求有独立作用域，但共用同一份 workspace。
    private static readonly SemaphoreSlim RemoteLock = new(1, 1);

    /// <summary>Home Server 状态数据库。</summary>
    private readonly BocchiDbContext _db;

    /// <summary>内容 workspace Git 仓库。</summary>
    private readonly IContentRepository _repository;

    /// <summary>DataRoot 布局，用于备份导入前的 workspace。</summary>
    private readonly BocchiDataLayout _layout;

    /// <summary>Git provider 连接服务。</summary>
    private readonly GitProviderConnectionService _connections;

    private readonly SiteProfileSettingsService _siteProfile;
    private readonly LocalizationSettingsService _localization;
    private readonly CategoryTreeService _categories;
    private readonly ContentScanner _scanner;

    /// <summary>时间来源，测试可替换。</summary>
    private readonly TimeProvider _time;

    /// <summary>构造内容 workspace remote 服务。</summary>
    public ContentWorkspaceRemoteService(
        BocchiDbContext db,
        IContentRepository repository,
        BocchiDataLayout layout,
        GitProviderConnectionService connections,
        SiteProfileSettingsService siteProfile,
        LocalizationSettingsService localization,
        CategoryTreeService categories,
        ContentScanner scanner,
        TimeProvider time)
    {
        _db = db;
        _repository = repository;
        _layout = layout;
        _connections = connections;
        _siteProfile = siteProfile;
        _localization = localization;
        _categories = categories;
        _scanner = scanner;
        _time = time;
    }

    /// <summary>列出已保存的内容 remote。</summary>
    public async Task<IReadOnlyList<ContentWorkspaceRemoteRecord>> ListAsync(CancellationToken cancellationToken = default)
        => await _db.ContentWorkspaceRemotes
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>保存内容 remote 配置；不会触发 push/pull。</summary>
    public async Task<ContentWorkspaceRemoteRecord> SaveAsync(
        ContentWorkspaceRemoteSaveInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var settings = Normalize(input);
        var now = _time.GetUtcNow();

        ContentWorkspaceRemoteRecord? record = null;
        if (input.Id is { } id && id > 0)
        {
            record = await _db.ContentWorkspaceRemotes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);
        }

        if (record is null)
        {
            record = new ContentWorkspaceRemoteRecord { CreatedAt = now };
            _db.ContentWorkspaceRemotes.Add(record);
        }

        record.RemoteName = settings.RemoteName;
        record.RemoteUrl = settings.RemoteUrl;
        record.Branch = settings.Branch;
        record.GitProviderConnectionId = input.GitProviderConnectionId;
        record.UpdatedAt = now;

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>配置本地 Git remote，并保存记录。</summary>
    public async Task<ContentWorkspaceRemoteRecord> ConnectAsync(
        ContentWorkspaceRemoteSaveInput input,
        CancellationToken cancellationToken = default)
    {
        await RemoteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await SaveAsync(input, cancellationToken).ConfigureAwait(false);
            await _repository.ConfigureRemoteAsync(ToSettings(record), cancellationToken).ConfigureAwait(false);
            return record;
        }
        finally
        {
            RemoteLock.Release();
        }
    }

    /// <summary>推送内容 workspace；失败会以脱敏状态写回记录。</summary>
    public Task<ContentRemoteOperationResult> PushAsync(int id, CancellationToken cancellationToken = default)
        => RunRemoteOperationAsync(id, RemoteOperation.Push, cancellationToken);

    /// <summary>执行 fast-forward pull；dirty 或分叉历史会失败。</summary>
    public Task<ContentRemoteOperationResult> PullFastForwardAsync(int id, CancellationToken cancellationToken = default)
        => RunRemoteOperationAsync(id, RemoteOperation.Pull, cancellationToken);

    /// <summary>导入已有内容仓库：先备份当前 workspace，再 clone 远端内容。</summary>
    public Task<ContentRemoteOperationResult> ImportExistingAsync(int id, CancellationToken cancellationToken = default)
        => RunRemoteOperationAsync(id, RemoteOperation.Import, cancellationToken);

    private async Task<ContentRemoteOperationResult> RunRemoteOperationAsync(
        int id,
        RemoteOperation operation,
        CancellationToken cancellationToken)
    {
        await RemoteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await LoadTrackedAsync(id, cancellationToken).ConfigureAwait(false);
            return await RunUnderLockAsync(record, operation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RemoteLock.Release();
        }
    }

    private async Task<ContentRemoteOperationResult> RunUnderLockAsync(
        ContentWorkspaceRemoteRecord record,
        RemoteOperation operation,
        CancellationToken cancellationToken)
    {
        ContentRemoteCredential? credential = null;
        ProjectionSnapshot? projections = null;
        string? backupPath = null;
        string? previousHead = null;
        var restoreWorkspace = false;
        try
        {
            var settings = ToSettings(record);
            credential = await ResolveCredentialAsync(record.GitProviderConnectionId, cancellationToken).ConfigureAwait(false);
            ContentRemoteOperationResult result;
            switch (operation)
            {
                case RemoteOperation.Import:
                    backupPath = MoveWorkspaceToImportBackup();
                    restoreWorkspace = true;
                    result = await _repository.CloneIntoEmptyWorkspaceAsync(settings, credential, cancellationToken).ConfigureAwait(false);
                    break;
                case RemoteOperation.Pull:
                    (backupPath, previousHead) = await CreatePullCheckpointAsync(cancellationToken).ConfigureAwait(false);
                    result = await _repository.PullFastForwardAsync(settings, credential, cancellationToken).ConfigureAwait(false);
                    restoreWorkspace = result.CommitSha != previousHead;
                    break;
                default:
                    result = await _repository.PushAsync(settings, credential, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (operation != RemoteOperation.Push)
            {
                WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(_layout.Workspace.SiteSettingsFile);
                projections = await SnapshotProjectionsAsync(cancellationToken).ConfigureAwait(false);
                restoreWorkspace = true;
                await RefreshWorkspaceAsync(operation == RemoteOperation.Import, cancellationToken).ConfigureAwait(false);
            }

            result = result with { Message = SanitizeMessage(result.Message, credential) };
            ApplyResult(record, result);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (operation == RemoteOperation.Pull)
            {
                DeleteCheckpointBestEffort(backupPath!);
            }

            return result;
        }
        catch (Exception ex)
        {
            var recoveryErrors = new List<string>();
            if (previousHead is not null && !restoreWorkspace)
            {
                try
                {
                    var current = await _repository.GetStatusAsync(CancellationToken.None).ConfigureAwait(false);
                    restoreWorkspace = current.HeadCommitSha != previousHead;
                    if (!restoreWorkspace)
                    {
                        // Fetch、dirty 或分叉失败可能发生在切换前；保留这段时间新出现的本地编辑。
                        if (current.DirtyFileCount == 0)
                        {
                            DeleteCheckpointBestEffort(backupPath!);
                        }
                        else
                        {
                            recoveryErrors.Add($"HEAD 未切换，已保留当前文件与拉取前检查点 {backupPath}");
                        }
                    }
                }
                catch (Exception statusError)
                {
                    recoveryErrors.Add($"无法确认 HEAD，检查点保留在 {backupPath}：{statusError.Message}");
                }
            }

            await RestoreAsync(restoreWorkspace ? backupPath : null, projections, recoveryErrors).ConfigureAwait(false);
            var summary = recoveryErrors.Count == 0
                ? ex.Message
                : $"{ex.Message} 恢复未完成：{string.Join("；", recoveryErrors)}";
            ApplyResult(record, new ContentRemoteOperationResult("failed", SanitizeMessage(summary, credential), null));
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            if (recoveryErrors.Count > 0 || ContainsCredential(ex, credential) || SanitizeMessage(ex.Message, credential) != ex.Message)
            {
                // 传给调用方的异常同样不能带上明文凭据。
                throw new ContentGitException(record.LastSyncMessage!);
            }

            throw;
        }
    }

    private async Task RefreshWorkspaceAsync(bool importing, CancellationToken cancellationToken)
    {
        if (importing)
        {
            // 缺少 YAML 的新站点从新默认值开始，不能从旧站点的投影导出。
            Detach<SiteProfileSettings>();
            Detach<LocalizationSettingsRecord>();
            Detach<CategoryTreeRecord>();
            await _db.SiteProfileSettings.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.LocalizationSettings.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await _db.CategoryTrees.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        await _siteProfile.EnsureAsync(cancellationToken).ConfigureAwait(false);
        await _localization.ReloadFromWorkspaceIfValidAsync(cancellationToken).ConfigureAwait(false);
        await _categories.ReloadFromWorkspaceIfValidAsync(cancellationToken).ConfigureAwait(false);

        // 扫描器逐条更新索引。先清空旧索引，才会清掉远端已删除的文件和条目。
        await ClearIndexAsync(cancellationToken).ConfigureAwait(false);
        var scan = await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        if (scan.SiteSettings is null)
        {
            var reason = scan.Errors.Count > 0 ? scan.Errors[0].Message : "未加载到站点设置。";
            throw new InvalidOperationException($"site.yaml 无效，拒绝同步：{reason}");
        }
    }

    private async Task ClearIndexAsync(CancellationToken cancellationToken)
    {
        Detach<ContentItemRecord>();
        Detach<ContentFileRecord>();
        await _db.ContentItems.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await _db.ContentFiles.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProjectionSnapshot> SnapshotProjectionsAsync(CancellationToken cancellationToken)
        => new(
            await _db.SiteProfileSettings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            await _db.LocalizationSettings.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            await _db.CategoryTrees.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            await _db.ContentFiles.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false),
            await _db.ContentItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false));

    private async Task RestoreAsync(string? backupPath, ProjectionSnapshot? projections, List<string> errors)
    {
        if (backupPath is not null)
        {
            try
            {
                RestoreWorkspace(backupPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"workspace（检查恢复目录 {backupPath}）：{ex.Message}");
            }
        }

        if (projections is not null)
        {
            try
            {
                await RestoreProjectionsAsync(projections).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Detach<SiteProfileSettings>();
                Detach<LocalizationSettingsRecord>();
                Detach<CategoryTreeRecord>();
                Detach<ContentFileRecord>();
                Detach<ContentItemRecord>();
                errors.Add($"数据库投影：{ex.Message}");
            }
        }
    }

    private async Task RestoreProjectionsAsync(ProjectionSnapshot snapshot)
    {
        // ContentScanner 使用独立 DbContext 逐批提交，失败时用原始行恢复，包括原主键。
        await using var transaction = await _db.Database.BeginTransactionAsync().ConfigureAwait(false);
        Detach<SiteProfileSettings>();
        Detach<LocalizationSettingsRecord>();
        Detach<CategoryTreeRecord>();
        await _db.SiteProfileSettings.ExecuteDeleteAsync().ConfigureAwait(false);
        await _db.LocalizationSettings.ExecuteDeleteAsync().ConfigureAwait(false);
        await _db.CategoryTrees.ExecuteDeleteAsync().ConfigureAwait(false);
        await ClearIndexAsync(CancellationToken.None).ConfigureAwait(false);

        _db.SiteProfileSettings.AddRange(snapshot.SiteProfiles);
        _db.LocalizationSettings.AddRange(snapshot.Localization);
        _db.CategoryTrees.AddRange(snapshot.Categories);
        _db.ContentFiles.AddRange(snapshot.Files);
        _db.ContentItems.AddRange(snapshot.Items);
        await _db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    private void Detach<TEntity>() where TEntity : class
    {
        foreach (var entry in _db.ChangeTracker.Entries<TEntity>().ToArray())
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task<ContentWorkspaceRemoteRecord> LoadTrackedAsync(int id, CancellationToken cancellationToken)
        => await _db.ContentWorkspaceRemotes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false)
           ?? throw new ContentGitException("内容 workspace remote 不存在。");

    private async Task<ContentRemoteCredential?> ResolveCredentialAsync(int? connectionId, CancellationToken cancellationToken)
    {
        if (connectionId is null)
        {
            return null;
        }

        var connection = await _connections.GetAsync(connectionId.Value, cancellationToken).ConfigureAwait(false)
            ?? throw new ContentGitException("Git provider 连接不存在。");
        var credentialJson = _connections.UnprotectCredentialJson(connection);
        if (connection.ProviderKey == GitProviderKeys.GitHub)
        {
            var credential = GitHubOAuthCredential.FromJson(credentialJson);
            return new ContentRemoteCredential("x-access-token", credential.AccessToken);
        }

        return null;
    }

    private static ContentRemoteSettings Normalize(ContentWorkspaceRemoteSaveInput input)
    {
        var settings = new ContentRemoteSettings(
            string.IsNullOrWhiteSpace(input.RemoteName) ? "origin" : input.RemoteName.Trim(),
            input.RemoteUrl.Trim(),
            string.IsNullOrWhiteSpace(input.Branch) ? "main" : input.Branch.Trim());
        if (Uri.TryCreate(settings.RemoteUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            throw new ContentGitException("内容 remote URL 不能包含用户名、token 或密码。");
        }

        return settings;
    }

    private static ContentRemoteSettings ToSettings(ContentWorkspaceRemoteRecord record)
        => new(record.RemoteName, record.RemoteUrl, record.Branch);

    private void ApplyResult(ContentWorkspaceRemoteRecord record, ContentRemoteOperationResult result)
    {
        record.LastSyncStatus = result.Status;
        record.LastSyncMessage = result.Message;
        record.LastSyncedAt = _time.GetUtcNow();
        record.UpdatedAt = record.LastSyncedAt.Value;
    }

    private string MoveWorkspaceToImportBackup()
    {
        var stamp = _time.GetUtcNow().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(_layout.BackupsDirectory, "workspace-import", $"{stamp}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        if (Directory.Exists(_layout.WorkspaceRoot))
        {
            Directory.Move(_layout.WorkspaceRoot, backupPath);
        }

        return backupPath;
    }

    private async Task<(string Path, string Head)> CreatePullCheckpointAsync(CancellationToken cancellationToken)
    {
        var status = await _repository.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status.DirtyFileCount > 0)
        {
            throw new ContentGitException("内容 workspace 有未提交修改，请先提交后再拉取远端内容。");
        }

        if (status.HeadCommitSha is null)
        {
            throw new ContentGitException("本地内容仓库还没有提交，请使用导入已有仓库流程。");
        }

        // Git reset 只能恢复已跟踪文件。保留整个目录，才能恢复被切换覆盖的忽略文件和原 Git 引用。
        var checkpoint = CreateTemporaryWorkspacePath("pull");
        try
        {
            CopyDirectory(new DirectoryInfo(_layout.WorkspaceRoot), checkpoint, cancellationToken);
            return (checkpoint, status.HeadCommitSha);
        }
        catch
        {
            DeleteCheckpointBestEffort(checkpoint);
            throw;
        }
    }

    private string CreateTemporaryWorkspacePath(string purpose)
    {
        var parent = Path.Combine(_layout.CacheDirectory, "workspace-sync");
        Directory.CreateDirectory(parent);
        return Path.Combine(parent, $"{purpose}-{Guid.NewGuid():N}");
    }

    private static void CopyDirectory(DirectoryInfo source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                if (entry.LinkTarget is { } link)
                {
                    Directory.CreateSymbolicLink(target, link);
                }
                else
                {
                    CopyDirectory(directory, target, cancellationToken);
                }
            }
            else if (entry.LinkTarget is { } link)
            {
                File.CreateSymbolicLink(target, link);
            }
            else
            {
                File.Copy(entry.FullName, target);
            }
        }
    }

    private void RestoreWorkspace(string backupPath)
    {
        var workspaceRoot = _layout.WorkspaceRoot;
        var rejected = CreateTemporaryWorkspacePath("rejected");
        if (Directory.Exists(workspaceRoot))
        {
            Directory.Move(workspaceRoot, rejected);
        }

        if (Directory.Exists(backupPath))
        {
            Directory.Move(backupPath, workspaceRoot);
        }

        DeleteCheckpointBestEffort(rejected);
    }

    private static void DeleteCheckpointBestEffort(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string SanitizeMessage(string message, ContentRemoteCredential? credential)
        => PublishSecretSanitizer.Sanitize(
            string.IsNullOrWhiteSpace(message) ? "内容 workspace remote 操作失败。" : message, credential?.Secret);

    private static bool ContainsCredential(Exception exception, ContentRemoteCredential? credential)
        => credential?.Secret is { Length: > 0 } secret
            && exception.ToString().Contains(secret, StringComparison.Ordinal);

    /// <summary>对当前内容仓库执行的远端操作。</summary>
    private enum RemoteOperation
    {
        Push,
        Pull,
        Import,
    }

    /// <summary>Git 同步前可恢复的设置和内容索引。</summary>
    private sealed record ProjectionSnapshot(
        IReadOnlyList<SiteProfileSettings> SiteProfiles,
        IReadOnlyList<LocalizationSettingsRecord> Localization,
        IReadOnlyList<CategoryTreeRecord> Categories,
        IReadOnlyList<ContentFileRecord> Files,
        IReadOnlyList<ContentItemRecord> Items);
}

/// <summary>保存内容 workspace remote 的输入模型。</summary>
public sealed record ContentWorkspaceRemoteSaveInput(
    int? Id,
    string RemoteName,
    string RemoteUrl,
    string Branch,
    int? GitProviderConnectionId);
