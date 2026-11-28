using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Bocchi.ContentModel;
using Bocchi.Workspace;
using Bocchi.Workspace.Content;
using Bocchi.Workspace.Content.Loaders;
using Bocchi.Workspace.State;
using Bocchi.Workspace.Scanning;
using YamlDotNet.RepresentationModel;

namespace Bocchi.HomeServer.Services;

/// <summary>友链文件的编辑快照，版本用于防止多个窗口按旧序号覆盖数据。</summary>
public sealed record FriendLinksSnapshot(string Revision, IReadOnlyList<FriendLink> Links);

/// <summary>维护工作区的友链清单与头像。</summary>
public sealed class FriendLinksService(BocchiDataLayout layout, ContentScanner scanner, IContentStateStore store)
{
    /// <summary>单个头像最大字节数。</summary>
    public const int MaxAvatarBytes = 10 * 1024 * 1024;
    private static readonly SemaphoreSlim WriteLock = new(1);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".avif" };

    private async Task<string> ReadYamlAsync(CancellationToken token)
        => File.Exists(layout.Workspace.FriendsFile)
            ? await File.ReadAllTextAsync(layout.Workspace.FriendsFile, token).ConfigureAwait(false)
            : "friends: []";

    private static string Revision(string yaml) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(yaml)));

    /// <summary>按前台顺序读取友链。</summary>
    public async Task<FriendLinksSnapshot> ReadAsync(CancellationToken token = default)
    {
        var yaml = await ReadYamlAsync(token).ConfigureAwait(false);
        var result = FriendLinksLoader.Load(new ContentLocation(layout.WorkspaceRoot, "friends/friends.yaml"), yaml);
        if (result.Document is null || result.Errors.Any(error => error.Severity == ContentErrorSeverity.Error))
            throw new InvalidDataException("friends.invalidFile");

        return new(Revision(yaml), result.Document.OrderBy(link => link.Order).ToArray());
    }

    /// <summary>写入一条友链，保留已有条目内的扩展字段。</summary>
    public Task SaveAsync(string revision, int? index, FriendLink link, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (string.IsNullOrWhiteSpace(link.Name)) throw new InvalidDataException("friends.nameRequired");
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            throw new InvalidDataException("friends.invalidUrl");
        if (!Enum.IsDefined(link.Status)) throw new InvalidDataException("friends.invalidFile");
        return MutateAsync(revision, rows =>
        {
            if (rows.Where((_, position) => position != index)
                .Any(other => other.Children.TryGetValue("url", out var url) && url.ToString() == link.Url.Trim()))
                throw new InvalidDataException("friends.duplicateUrl");
            var row = index.HasValue ? rows[index.Value] : new YamlMappingNode();
            row.Children["name"] = link.Name.Trim();
            row.Children["url"] = link.Url.Trim();
            SetOptional(row, "avatar", link.Avatar?.Path);
            SetOptional(row, "description", link.Description);
            row.Children["tags"] = new YamlSequenceNode(link.Tags.Select(tag => new YamlScalarNode(tag)));
            row.Children["status"] = link.Status.ToString().ToLowerInvariant();
            if (!index.HasValue) rows.Add(row);
        }, token);
    }

    /// <summary>删除一条友链。</summary>
    public Task DeleteAsync(string revision, int index, CancellationToken token = default)
        => MutateAsync(revision, rows => rows.RemoveAt(index), token);

    /// <summary>将友链上移或下移一位。</summary>
    public Task MoveAsync(string revision, int index, int direction, CancellationToken token = default)
        => MutateAsync(revision, rows =>
        {
            if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
            var target = index + direction;
            (rows[index], rows[target]) = (rows[target], rows[index]);
        }, token);

    private static void SetOptional(YamlMappingNode row, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) row.Children.Remove(key);
        else row.Children[key] = value.Trim();
    }

    private async Task MutateAsync(string revision, Action<List<YamlMappingNode>> change, CancellationToken token)
    {
        await WriteLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(layout.Workspace.SiteSettingsFile);
            var yaml = await ReadYamlAsync(token).ConfigureAwait(false);
            if (Revision(yaml) != revision) throw new InvalidOperationException("friends.conflict");
            var stream = new YamlStream();
            using var reader = new StringReader(string.IsNullOrWhiteSpace(yaml) ? "friends: []" : yaml);
            stream.Load(reader);
            var sequence = (YamlSequenceNode)((YamlMappingNode)stream.Documents.Single().RootNode).Children["friends"];
            var rows = sequence.Children.Cast<YamlMappingNode>()
                .OrderBy(row => row.Children.TryGetValue("order", out var node) && int.TryParse(node.ToString(), out var n) ? n : 0).ToList();
            change(rows);
            sequence.Children.Clear();
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].Children["order"] = (i + 1).ToString(CultureInfo.InvariantCulture);
                sequence.Add(rows[i]);
            }
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            stream.Save(writer, assignAnchors: false);
            Directory.CreateDirectory(layout.Workspace.FriendsDirectory);
            var temp = Path.Combine(layout.Workspace.FriendsDirectory, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(temp, writer.ToString(), token).ConfigureAwait(false);
                File.Move(temp, layout.Workspace.FriendsFile, overwrite: true);
            }
            finally { File.Delete(temp); }
            // 扫描器按 URL 更新单项，先移除该文件的旧投影，才能清理被删或已改网址的友链。
            await store.DeleteContentBySourcePathAsync("friends/friends.yaml", CancellationToken.None).ConfigureAwait(false);
            await scanner.ScanAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally { WriteLock.Release(); }
    }

    private string AvatarDirectory()
    {
        var directory = Path.Combine(layout.Workspace.FriendsDirectory, "assets");
        if (new DirectoryInfo(layout.Workspace.FriendsDirectory).LinkTarget is not null ||
            new DirectoryInfo(directory).LinkTarget is not null)
            throw new InvalidDataException("friends.invalidAvatar");
        return directory;
    }

    /// <summary>读取本地头像预览，仅接受资产目录直属的普通图片。</summary>
    internal IResult PreviewAvatar(string fileName)
    {
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':') || !Extensions.Contains(Path.GetExtension(fileName)))
            return Results.NotFound();
        string directory;
        try { directory = AvatarDirectory(); }
        catch (InvalidDataException) { return Results.NotFound(); }
        var info = new FileInfo(Path.Combine(directory, fileName));
        if (!info.Exists || info.LinkTarget is not null) return Results.NotFound();
        var extension = info.Extension.ToLowerInvariant();
        var mime = extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".svg" => "image/svg+xml", _ => $"image/{extension[1..]}" };
        return Results.File(info.FullName, mime);
    }

    /// <summary>把头像写入专用资产目录，返回清单内可携带的相对路径。</summary>
    public async Task<string> UploadAvatarAsync(string fileName, Stream content, CancellationToken token = default)
    {
        WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(layout.Workspace.SiteSettingsFile);
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':') || !Extensions.Contains(Path.GetExtension(fileName)))
            throw new InvalidDataException("friends.invalidAvatar");
        var directory = AvatarDirectory();
        Directory.CreateDirectory(directory);
        var safe = EditorDraftService.CreateSafeAssetFileName(fileName);
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + read > MaxAvatarBytes) throw new InvalidDataException("friends.avatarTooLarge");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                if (output.Length == 0) throw new InvalidDataException("friends.invalidAvatar");
            }
            await WriteLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(layout.Workspace.SiteSettingsFile);
                var name = EditorDraftService.CreateUniqueAssetName(directory, safe);
                File.Move(temp, Path.Combine(directory, name));
                return $"assets/{name}";
            }
            finally { WriteLock.Release(); }
        }
        finally { File.Delete(temp); }
    }
}

/// <summary>后台头像预览仅允许管理员访问，草稿与刚上传的图片同样可预览。</summary>
public static class FriendAvatarEndpoints
{
    /// <summary>注册只读头像端点，并隔离直接打开 SVG 时的文档权限。</summary>
    public static void MapBocchiFriendAvatar(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/Admin/Site/Friends/Avatar/{fileName}", (string fileName, FriendLinksService friends, HttpContext context) =>
        {
            context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return friends.PreviewAvatar(fileName);
        }).RequireAuthorization("Admin");
    }
}
