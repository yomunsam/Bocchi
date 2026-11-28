using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

using Bocchi.Workspace;

using Microsoft.Data.Sqlite;

namespace Bocchi.HomeServer.Maintenance;

/// <summary>
/// DataRoot 备份与恢复。备份是一个 zip：数据库一致性快照 + Data Protection 密钥 + workspace + 已安装 Theme
/// 以及 state 下的其他文件；cache、logs、output、backups 都可再生或属于备份本身，不打包。
/// </summary>
public sealed class DataBackupService
{
    /// <summary>zip 内的清单文件名，恢复时用它确认这是 Bocchi 备份。</summary>
    public const string ManifestFileName = "bocchi-backup.json";

    /// <summary>当前备份格式版本。</summary>
    public const int FormatVersion = 1;

    /// <summary>不进入备份的顶层目录和文件（含服务运行时的锁文件）。</summary>
    private static readonly string[] ExcludedTopLevel = ["backups", "cache", "logs", "output", Hosting.DataRootLock.FileName];

    /// <summary>
    /// 恢复时保留的顶层条目。cache/output 会被清掉：它们能重新生成，留着旧的会让恢复后的第一次发布用上恢复前的站点。
    /// </summary>
    private static readonly string[] KeptOnRestore = ["backups", "logs", Hosting.DataRootLock.FileName];

    /// <summary>普通归档不沿符号链接或其他重解析点递归。</summary>
    private static readonly EnumerationOptions ArchiveEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    private readonly BocchiDataLayout _layout;
    private readonly TimeProvider _time;

    /// <summary>创建备份服务。</summary>
    public DataBackupService(BocchiDataLayout layout, TimeProvider time)
    {
        _layout = layout;
        _time = time;
    }

    /// <summary>
    /// 创建完整备份。服务运行中也可以执行：数据库走 SQLite online backup，拿到的是一致快照。
    /// </summary>
    /// <param name="outputPath">zip 输出路径；为空时写到 <c>&lt;data&gt;/backups/</c>。</param>
    /// <returns>实际写出的 zip 路径。</returns>
    public string CreateBackup(string? outputPath = null)
    {
        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(_layout.BackupsDirectory, $"bocchi-backup-{Stamp()}.zip")
            : Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var hasDatabase = File.Exists(_layout.SqliteDatabasePath) &&
            !IsLink(new DirectoryInfo(_layout.StateDirectory)) &&
            !IsLink(new FileInfo(_layout.SqliteDatabasePath));
        var snapshotDirectory = hasDatabase ? Directory.CreateTempSubdirectory("bocchi-backup-db-") : null;
        try
        {
            string? snapshot = null;
            if (snapshotDirectory is not null)
            {
                snapshot = Path.Combine(snapshotDirectory.FullName, "snapshot.sqlite");
                SnapshotDatabase(_layout.SqliteDatabasePath, snapshot);
            }

            using var zip = ZipFile.Open(target, ZipArchiveMode.Create);
            WriteManifest(zip);
            if (snapshot is not null)
            {
                zip.CreateEntryFromFile(snapshot, ToEntryName(_layout.SqliteDatabasePath), CompressionLevel.Optimal);
            }

            foreach (var file in EnumerateBackupFiles(target))
            {
                zip.CreateEntryFromFile(file, ToEntryName(file), CompressionLevel.Optimal);
            }
        }
        finally
        {
            snapshotDirectory?.Delete(recursive: true);
        }

        return target;
    }

    /// <summary>仅归档 workspace 内的内容文件，各层的 .git 文件、目录和符号链接均排除。</summary>
    public string CreateWorkspaceExport(string? outputPath = null)
    {
        var target = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(_layout.BackupsDirectory, $"bocchi-workspace-{Stamp()}.zip")
            : Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var workspace = new DirectoryInfo(_layout.WorkspaceRoot);
        var destination = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (destination)
            using (var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                if (workspace.Exists && !IsLink(workspace))
                {
                    var files = EnumerateArchiveFiles(workspace, entry =>
                        entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || entry.FullName == target);
                    foreach (var file in files)
                    {
                        var name = Path.GetRelativePath(workspace.FullName, file).Replace(Path.DirectorySeparatorChar, '/');
                        if (name.Contains('\\'))
                        {
                            throw new InvalidDataException("工作区文件名包含 ZIP 不支持的路径分隔符。");
                        }

                        zip.CreateEntryFromFile(file, name, CompressionLevel.Optimal);
                    }
                }
            }
        }
        catch
        {
            File.Delete(target);
            throw;
        }

        return target;
    }

    /// <summary>
    /// 从备份恢复。必须在服务停止时执行（调用方负责先拿到 <see cref="Hosting.DataRootLock"/>）。DataRoot 已有数据时需要 <paramref name="force"/>：
    /// 先把现有数据另做一份备份，再清空（保留 backups/logs）后解压。cache/output 无论如何都会清空。
    /// </summary>
    /// <returns>强制恢复前自动生成的备份路径；DataRoot 原本为空时为 <c>null</c>。</returns>
    public string? Restore(string backupPath, bool force)
    {
        var source = Path.GetFullPath(backupPath);
        using var zip = ZipFile.OpenRead(source);
        ValidateManifest(zip);
        // 先把所有条目校验完，有问题就在动现有数据之前退出
        var plan = PlanExtraction(zip);

        string? safetyBackup = null;
        if (HasRestorableData())
        {
            if (!force)
            {
                throw new InvalidOperationException(
                    $"数据目录 {_layout.DataRoot} 里已有数据。确认要覆盖时加 --force（会先自动备份现有数据）。");
            }

            safetyBackup = CreateBackup(Path.Combine(_layout.BackupsDirectory, $"bocchi-before-restore-{Stamp()}.zip"));
        }

        ClearForRestore();

        foreach (var (entry, destination) in plan)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }

        return safetyBackup;
    }

    /// <summary>
    /// 校验全部条目并算出解压目标：拒绝绝对路径、越出数据目录的路径，以及落到不属于备份范围的目录（如 backups、logs）的条目。
    /// </summary>
    private List<(ZipArchiveEntry Entry, string Destination)> PlanExtraction(ZipArchive zip)
    {
        var root = Path.GetFullPath(_layout.DataRoot) + Path.DirectorySeparatorChar;
        var plan = new List<(ZipArchiveEntry, string)>();
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == ManifestFileName || entry.FullName.EndsWith('/'))
            {
                continue;
            }

            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (Path.IsPathRooted(entry.FullName) || !destination.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"备份中的路径 '{entry.FullName}' 越出了数据目录。");
            }

            var top = Path.GetRelativePath(root, destination).Split(Path.DirectorySeparatorChar)[0];
            if (ExcludedTopLevel.Contains(top, StringComparer.Ordinal))
            {
                throw new InvalidDataException($"备份中的路径 '{entry.FullName}' 不属于可恢复的数据。");
            }

            plan.Add((entry, destination));
        }

        return plan;
    }

    /// <summary>
    /// 用 SQLite online backup 把数据库复制成一个独立文件（包含 WAL 中尚未 checkpoint 的数据）。
    /// </summary>
    public static void SnapshotDatabase(string databasePath, string destinationPath)
    {
        using (var source = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False"))
        using (var destination = new SqliteConnection($"Data Source={destinationPath};Pooling=False"))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }
    }

    /// <summary>备份文件名使用的 UTC 时间戳。</summary>
    public string Stamp()
        => _time.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private IEnumerable<string> EnumerateBackupFiles(string destination)
    {
        var root = new DirectoryInfo(_layout.DataRoot);
        if (!root.Exists)
        {
            yield break;
        }

        var databaseFiles = new[] { "", "-wal", "-shm", "-journal" }
            .Select(suffix => _layout.SqliteDatabasePath + suffix)
            .ToHashSet(StringComparer.Ordinal);
        var rootPath = Path.TrimEndingDirectorySeparator(root.FullName);
        foreach (var file in EnumerateArchiveFiles(root, entry =>
            entry.FullName == destination ||
            entry.FullName == _layout.ThemeBackupsDirectory ||
            (Path.GetDirectoryName(entry.FullName) == rootPath && ExcludedTopLevel.Contains(entry.Name, StringComparer.Ordinal))))
        {
            if (!databaseFiles.Contains(file))
            {
                yield return file;
            }
        }
    }

    private static IEnumerable<string> EnumerateArchiveFiles(DirectoryInfo directory, Func<FileSystemInfo, bool> exclude)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos("*", ArchiveEnumeration))
        {
            if (exclude(entry) || IsLink(entry))
            {
                continue;
            }

            if (entry is DirectoryInfo child)
            {
                foreach (var file in EnumerateArchiveFiles(child, exclude))
                {
                    yield return file;
                }
            }
            else
            {
                yield return entry.FullName;
            }
        }
    }

    private static bool IsLink(FileSystemInfo entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private bool HasRestorableData()
        => Directory.Exists(_layout.DataRoot)
            && Directory.EnumerateFileSystemEntries(_layout.DataRoot)
                .Any(path => !ExcludedTopLevel.Contains(Path.GetFileName(path), StringComparer.Ordinal));

    private void ClearForRestore()
    {
        if (!Directory.Exists(_layout.DataRoot))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFileSystemEntries(_layout.DataRoot))
        {
            if (KeptOnRestore.Contains(Path.GetFileName(path), StringComparer.Ordinal))
            {
                continue;
            }

            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
    }

    private void WriteManifest(ZipArchive zip)
    {
        var entry = zip.CreateEntry(ManifestFileName);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, new BackupManifest(FormatVersion, _time.GetUtcNow(), ServerInfo.Version));
    }

    private static void ValidateManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestFileName)
            ?? throw new InvalidDataException("这不是 Bocchi 备份文件（缺少 bocchi-backup.json）。");
        using var stream = entry.Open();
        var manifest = JsonSerializer.Deserialize<BackupManifest>(stream);
        if (manifest?.Format != FormatVersion)
        {
            throw new InvalidDataException($"不支持的备份格式版本：{manifest?.Format}。");
        }
    }

    private string ToEntryName(string file)
        => Path.GetRelativePath(_layout.DataRoot, file).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>zip 内清单。</summary>
    private sealed record BackupManifest(int Format, DateTimeOffset CreatedAt, string BocchiVersion);
}
