using System.Globalization;

using Bocchi.ContentModel;
using Bocchi.HomeServer.Data;
using Bocchi.Workspace;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using YamlDotNet.RepresentationModel;

namespace Bocchi.HomeServer.Services;

/// <summary>
/// 站点基础设置服务。workspace 的 <c>site.yaml</c> 是站点内容设置的权威来源；
/// 数据库保留一份投影供后台查询。启动时从 workspace 灌库，禁止用默认值盖掉已有文件。
/// </summary>
public sealed class SiteProfileSettingsService
{
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);

    private readonly BocchiDbContext _db;
    private readonly BocchiDataLayout _layout;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteProfileSettingsService> _logger;

    /// <summary>构造站点基础设置服务。</summary>
    public SiteProfileSettingsService(
        BocchiDbContext db,
        BocchiDataLayout layout,
        TimeProvider time,
        ILogger<SiteProfileSettingsService> logger)
    {
        _db = db;
        _layout = layout;
        _time = time;
        _logger = logger;
    }

    /// <summary>读取单站点基础设置；缺失时创建默认值。</summary>
    public async Task<SiteProfileSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _db.SiteProfileSettings
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (settings is not null)
        {
            return settings;
        }

        settings = CreateDefaultSettings();
        _db.SiteProfileSettings.Add(settings);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return settings;
    }

    /// <summary>
    /// 启动时同步：若 workspace 已有 <c>site.yaml</c>，以文件为准灌入数据库；
    /// 仅当文件不存在时才把数据库投影写出。绝不在启动时用 DB 默认值覆盖已有文件。
    /// 非法或过新的 <c>formatVersion</c> 拒绝灌库，并保留文件。
    /// </summary>
    public Task EnsureAsync(CancellationToken cancellationToken = default)
        => ReloadFromWorkspaceIfValidAsync(cancellationToken);

    /// <summary>重新读取站点 YAML 并同步数据库；文件缺失时沿用初始化逻辑。</summary>
    public async Task ReloadFromWorkspaceIfValidAsync(CancellationToken cancellationToken = default)
    {
        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReloadUnderLockAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private async Task ReloadUnderLockAsync(CancellationToken cancellationToken)
    {
        var file = _layout.Workspace.SiteSettingsFile;
        if (File.Exists(file) && new FileInfo(file).Length > 0)
        {
            var root = await LoadSiteYamlRootAsync(file, cancellationToken).ConfigureAwait(false);
            await ImportWorkspaceIntoDbAsync(root, cancellationToken).ConfigureAwait(false);
            return;
        }

        var settings = await GetAsync(cancellationToken).ConfigureAwait(false);
        await WriteWorkspaceSiteYamlAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存站点基础约定：先写 workspace，再更新数据库投影。过新 formatVersion 拒绝。</summary>
    public async Task SaveAsync(SiteProfileSettingsUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(_layout.Workspace.SiteSettingsFile);

            var settings = await GetAsync(cancellationToken).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            Apply(settings, update, now.Year.ToString(CultureInfo.InvariantCulture));
            settings.UpdatedAt = now;
            await WriteWorkspaceSiteYamlAsync(settings, cancellationToken).ConfigureAwait(false);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    /// <summary>在锁内读取工作区的作者、功能与抓取设置。</summary>
    public async Task<SiteExtendedSettings> GetExtendedSettingsAsync(CancellationToken cancellationToken = default)
    {
        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return ReadExtended(await LoadExtendedRootAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    /// <summary>只更新扩展字段，保留基础资料以及用户自定义的 YAML 键。</summary>
    public async Task SaveExtendedSettingsAsync(SiteExtendedSettings update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var value = NormalizeExtended(update);
        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = _layout.Workspace.SiteSettingsFile;
            WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(file);
            var root = await LoadExtendedRootAsync(cancellationToken).ConfigureAwait(false);
            var current = ReadExtended(root);
            if (current.Social.SequenceEqual(value.Social) && current.RobotsAllow.SequenceEqual(value.RobotsAllow) &&
                current.RobotsDisallow.SequenceEqual(value.RobotsDisallow) &&
                current with { Social = value.Social, RobotsAllow = value.RobotsAllow, RobotsDisallow = value.RobotsDisallow } == value)
            {
                return;
            }

            var author = ChildMap(root, "author");
            SetOptional(author, "name", value.AuthorName);
            SetOptional(author, "bio", value.AuthorBio);
            SetOptional(author, "email", value.AuthorEmail);
            SetOptional(author, "avatar", value.AuthorAvatar);
            if (author.Children.Count == 0)
            {
                root.Children.Remove("author");
            }
            else
            {
                root.Children["author"] = author;
            }

            if (!current.Social.SequenceEqual(value.Social))
            {
                var previous = ChildSequence(root, "social").Children.OfType<YamlMappingNode>().ToList();
                var matches = new YamlMappingNode?[value.Social.Count];
                // 先匹配完整链接，再匹配仅改动一个字段的链接，避免抢用其他行的附加属性。
                MatchRows((row, link) => GetScalar(row, "platform") == link.Platform && GetScalar(row, "url") == link.Url);
                MatchRows((row, link) => GetScalar(row, "platform") == link.Platform || GetScalar(row, "url") == link.Url);
                if (current.Social.Count == value.Social.Count)
                {
                    MatchRows((_, _) => true);
                }

                var social = new YamlSequenceNode();
                for (var index = 0; index < value.Social.Count; index++)
                {
                    var entry = matches[index] ?? new YamlMappingNode();
                    SetScalar(entry, "platform", value.Social[index].Platform);
                    SetScalar(entry, "url", value.Social[index].Url);
                    social.Add(entry);
                }

                void MatchRows(Func<YamlMappingNode, SocialLink, bool> matchesLink)
                {
                    for (var index = 0; index < value.Social.Count; index++)
                    {
                        if (matches[index] is null && previous.Find(row => matchesLink(row, value.Social[index])) is { } row)
                        {
                            matches[index] = row;
                            previous.Remove(row);
                        }
                    }
                }

                root.Children["social"] = social;
            }

            SetScalar(root, "enableRss", value.EnableRss ? "true" : "false");
            SetScalar(root, "enableSearch", value.EnableSearch ? "true" : "false");
            SetScalar(root, "enableSitemap", value.EnableSitemap ? "true" : "false");
            SetScalar(root, "feedItemCount", value.FeedItemCount.ToString(CultureInfo.InvariantCulture));
            var robots = ChildMap(root, "robots");
            robots.Children["allow"] = new YamlSequenceNode(value.RobotsAllow.Select(path => new YamlScalarNode(path)));
            robots.Children["disallow"] = new YamlSequenceNode(value.RobotsDisallow.Select(path => new YamlScalarNode(path)));
            root.Children["robots"] = robots;
            await WriteYamlAsync(file, root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private async Task<YamlMappingNode> LoadExtendedRootAsync(CancellationToken cancellationToken)
    {
        var file = _layout.Workspace.SiteSettingsFile;
        if (!File.Exists(file))
        {
            await ReloadUnderLockAsync(cancellationToken).ConfigureAwait(false);
        }

        return await LoadSiteYamlRootAsync(file, cancellationToken).ConfigureAwait(false);
    }

    private static YamlMappingNode ChildMap(YamlMappingNode root, string key)
        => root.Children.TryGetValue(key, out var child) && child is YamlMappingNode mapping ? mapping : new YamlMappingNode();

    private static YamlSequenceNode ChildSequence(YamlMappingNode root, string key)
        => root.Children.TryGetValue(key, out var child) && child is YamlSequenceNode sequence ? sequence : new YamlSequenceNode();

    private static SiteExtendedSettings ReadExtended(YamlMappingNode root)
    {
        var author = ChildMap(root, "author");
        var robots = ChildMap(root, "robots");
        var allow = Paths(ChildSequence(robots, "allow").Children.OfType<YamlScalarNode>().Select(node => node.Value));
        bool Enabled(string key) => !bool.TryParse(GetScalar(root, key), out var enabled) || enabled;
        return new SiteExtendedSettings
        {
            AuthorName = GetScalar(author, "name"),
            AuthorBio = GetScalar(author, "bio"),
            AuthorEmail = GetScalar(author, "email"),
            AuthorAvatar = GetScalar(author, "avatar"),
            Social = ChildSequence(root, "social").Children.OfType<YamlMappingNode>()
                .Select(row => new SocialLink(GetScalar(row, "platform") ?? "", GetScalar(row, "url") ?? ""))
                .Where(link => !string.IsNullOrWhiteSpace(link.Platform) && !string.IsNullOrWhiteSpace(link.Url)).ToList(),
            EnableRss = Enabled("enableRss"),
            EnableSitemap = Enabled("enableSitemap"),
            EnableSearch = Enabled("enableSearch"),
            FeedItemCount = int.TryParse(GetScalar(root, "feedItemCount"), CultureInfo.InvariantCulture, out var count) ? Math.Max(1, count) : 20,
            RobotsAllow = allow.Count == 0 ? ["/"] : allow,
            RobotsDisallow = Paths(ChildSequence(robots, "disallow").Children.OfType<YamlScalarNode>().Select(node => node.Value)),
        };
    }

    private static List<string> Paths(IEnumerable<string?> paths)
        => paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!.Trim()).ToList();

    private static SiteExtendedSettings NormalizeExtended(SiteExtendedSettings update)
    {
        if (update.FeedItemCount is < 1 or > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(update), "Feed item count must be between 1 and 200.");
        }

        if (update.AuthorAvatar?.Any(char.IsControl) == true ||
            update.AuthorAvatar?.TrimStart().StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new ArgumentException("Invalid avatar path.", nameof(update));
        }

        var social = new List<SocialLink>();
        foreach (var link in update.Social)
        {
            if (string.IsNullOrWhiteSpace(link.Platform) || string.IsNullOrWhiteSpace(link.Url) || link.Url.Trim().Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) ||
                !Uri.TryCreate(link.Url.Trim(), UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https" or "mailto") ||
                (uri.Scheme == "mailto" ? !System.Net.Mail.MailAddress.TryCreate(uri.OriginalString[7..].Split('?')[0], out _) : string.IsNullOrEmpty(uri.Host)))
            {
                throw new ArgumentException("Invalid social link.", nameof(update));
            }

            social.Add(new SocialLink(link.Platform.Trim(), link.Url.Trim()));
        }

        static string? Optional(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var allow = Paths(update.RobotsAllow);
        return update with
        {
            AuthorName = Optional(update.AuthorName), AuthorBio = Optional(update.AuthorBio),
            AuthorEmail = Optional(update.AuthorEmail), AuthorAvatar = Optional(update.AuthorAvatar),
            Social = social, RobotsAllow = allow.Count == 0 ? ["/"] : allow, RobotsDisallow = Paths(update.RobotsDisallow),
        };
    }

    private static void SetOptional(YamlMappingNode map, string key, string? value)
    {
        if (value is null)
        {
            map.Children.Remove(key);
        }
        else
        {
            SetScalar(map, key, value);
        }
    }

    /// <summary>
    /// 由 localization 权威同步 <c>site.yaml</c> 的 <c>language</c> 与数据库投影，避免两处漂移。
    /// </summary>
    public async Task SyncLanguageAsync(string language, CancellationToken cancellationToken = default)
    {
        var normalized = string.IsNullOrWhiteSpace(language) ? "zh-CN" : language.Trim();
        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var file = _layout.Workspace.SiteSettingsFile;
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                await ReloadUnderLockAsync(cancellationToken).ConfigureAwait(false);
            }

            var root = await LoadSiteYamlRootAsync(file, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(GetScalar(root, "language"), normalized, StringComparison.Ordinal))
            {
                SetScalar(root, "language", normalized);
                await WriteYamlAsync(file, root, cancellationToken).ConfigureAwait(false);
            }

            await ImportWorkspaceIntoDbAsync(root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private SiteProfileSettings CreateDefaultSettings()
    {
        var year = _time.GetUtcNow().Year.ToString(CultureInfo.InvariantCulture);
        return new SiteProfileSettings
        {
            Id = 1,
            CopyrightNotice = $"Copyright © {year} Bocchi.",
            UpdatedAt = _time.GetUtcNow(),
        };
    }

    private static void Apply(SiteProfileSettings settings, SiteProfileSettingsUpdate update, string currentYear)
    {
        settings.SiteName = NormalizeRequired(update.SiteName, "Bocchi");
        settings.DefaultTitle = NormalizeRequired(update.DefaultTitle, settings.SiteName);
        settings.Description = NormalizeOptional(update.Description);
        settings.PublicBaseUrl = NormalizePublicBaseUrl(update.PublicBaseUrl);
        settings.CopyrightNotice = NormalizeRequired(update.CopyrightNotice, $"Copyright © {currentYear} {settings.SiteName}.");
        settings.Language = NormalizeRequired(update.Language, "zh-CN");
        settings.TimeZone = NormalizeRequired(update.TimeZone, "Asia/Shanghai");
        settings.DefaultThemeId = NormalizeRequired(update.DefaultThemeId, "bocchi-mono");
    }

    /// <summary>从已有 site.yaml 读取站点资料字段并写入 DB；与 DB 冲突时保留文件并记 Warning。</summary>
    private async Task ImportWorkspaceIntoDbAsync(YamlMappingNode root, CancellationToken cancellationToken)
    {
        var fromFile = ReadProfileFields(root);
        var settings = await GetAsync(cancellationToken).ConfigureAwait(false);
        await _db.Entry(settings).ReloadAsync(cancellationToken).ConfigureAwait(false);

        if (!ProfileDiffers(settings, fromFile))
        {
            return;
        }

        _logger.LogWarning("site.yaml 与数据库站点资料不一致，以 workspace 为准。");
        settings.SiteName = fromFile.SiteName;
        settings.DefaultTitle = fromFile.DefaultTitle;
        settings.Description = fromFile.Description;
        settings.PublicBaseUrl = fromFile.PublicBaseUrl;
        settings.CopyrightNotice = fromFile.CopyrightNotice;
        settings.Language = fromFile.Language;
        settings.TimeZone = fromFile.TimeZone;
        settings.DefaultThemeId = fromFile.DefaultThemeId;
        settings.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteWorkspaceSiteYamlAsync(SiteProfileSettings settings, CancellationToken cancellationToken)
    {
        var file = _layout.Workspace.SiteSettingsFile;
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var root = await LoadSiteYamlRootAsync(file, cancellationToken).ConfigureAwait(false);
        if (File.Exists(file) && root.Children.Count > 0 && !ProfileDiffers(settings, ReadProfileFields(root)))
        {
            return;
        }

        SetScalar(root, "formatVersion", WorkspaceFormatVersion.Current.ToString(CultureInfo.InvariantCulture));
        SetScalar(root, "title", settings.SiteName);
        SetScalar(root, "defaultTitle", settings.DefaultTitle);
        SetScalar(root, "description", settings.Description);
        SetScalar(root, "language", settings.Language);
        SetScalar(root, "timeZone", settings.TimeZone);
        SetScalar(root, "baseUrl", settings.PublicBaseUrl);
        SetScalar(root, "copyright", settings.CopyrightNotice);
        SetScalar(root, "defaultThemeId", settings.DefaultThemeId);
        await WriteYamlAsync(file, root, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteYamlAsync(string file, YamlMappingNode root, CancellationToken cancellationToken)
    {
        var stream = new YamlStream(new YamlDocument(root));
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        stream.Save(writer, assignAnchors: false);
        var yaml = writer.ToString();
        if (File.Exists(file) && await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false) == yaml)
        {
            return;
        }

        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, yaml, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static ProfileFields ReadProfileFields(YamlMappingNode root)
    {
        var year = DateTimeOffset.UtcNow.Year.ToString(CultureInfo.InvariantCulture);
        var siteName = NormalizeRequired(GetScalar(root, "title"), "Bocchi");
        return new ProfileFields(
            SiteName: siteName,
            DefaultTitle: NormalizeRequired(GetScalar(root, "defaultTitle"), siteName),
            Description: NormalizeOptional(GetScalar(root, "description")),
            PublicBaseUrl: NormalizePublicBaseUrl(GetScalar(root, "baseUrl")),
            CopyrightNotice: NormalizeRequired(GetScalar(root, "copyright"), $"Copyright © {year} {siteName}."),
            Language: NormalizeRequired(GetScalar(root, "language"), "zh-CN"),
            TimeZone: NormalizeRequired(GetScalar(root, "timeZone"), "Asia/Shanghai"),
            DefaultThemeId: NormalizeRequired(GetScalar(root, "defaultThemeId"), "bocchi-mono"));
    }

    private static bool ProfileDiffers(SiteProfileSettings db, ProfileFields file)
        => !string.Equals(db.SiteName, file.SiteName, StringComparison.Ordinal)
           || !string.Equals(db.DefaultTitle, file.DefaultTitle, StringComparison.Ordinal)
           || !string.Equals(db.Description, file.Description, StringComparison.Ordinal)
           || !string.Equals(db.PublicBaseUrl, file.PublicBaseUrl, StringComparison.Ordinal)
           || !string.Equals(db.CopyrightNotice, file.CopyrightNotice, StringComparison.Ordinal)
           || !string.Equals(db.Language, file.Language, StringComparison.Ordinal)
           || !string.Equals(db.TimeZone, file.TimeZone, StringComparison.Ordinal)
           || !string.Equals(db.DefaultThemeId, file.DefaultThemeId, StringComparison.Ordinal);

    private static async Task<YamlMappingNode> LoadSiteYamlRootAsync(string file, CancellationToken cancellationToken)
    {
        if (!File.Exists(file))
        {
            return new YamlMappingNode();
        }

        await using var input = File.OpenRead(file);
        using var reader = new StreamReader(input);
        var raw = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new YamlMappingNode();
        }

        try
        {
            var stream = new YamlStream();
            using var stringReader = new StringReader(raw);
            stream.Load(stringReader);
            if (stream.Documents.Count == 0)
            {
                return new YamlMappingNode();
            }

            if (stream.Documents[0].RootNode is YamlMappingNode root
                && WorkspaceFormatVersion.TryReadFormatVersion(root, out var version))
            {
                WorkspaceFormatVersion.ThrowIfNewerThanCurrent(version);
                return root;
            }
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new InvalidOperationException("无法解析 site.yaml，拒绝写入与灌库。", ex);
        }

        throw new InvalidOperationException("site.yaml 必须是映射，formatVersion 须为正整数。");
    }

    private static void SetScalar(YamlMappingNode root, string key, string value)
    {
        root.Children[new YamlScalarNode(key)] = new YamlScalarNode(value);
    }

    private static string? GetScalar(YamlMappingNode root, string key)
    {
        var nodeKey = new YamlScalarNode(key);
        if (!root.Children.TryGetValue(nodeKey, out var node) || node is not YamlScalarNode scalar)
        {
            return null;
        }

        return scalar.Value;
    }

    private static string NormalizeRequired(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static string NormalizePublicBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return string.Empty;
        }

        var absolute = uri.AbsoluteUri;
        return absolute.Length > 0 && absolute[^1] == '/' ? absolute : absolute + "/";
    }

    private sealed record ProfileFields(
        string SiteName,
        string DefaultTitle,
        string Description,
        string PublicBaseUrl,
        string CopyrightNotice,
        string Language,
        string TimeZone,
        string DefaultThemeId);
}

/// <summary>站点基础设置保存输入。它只覆盖 Home Server 拥有的固定站点字段。</summary>
public sealed record SiteProfileSettingsUpdate
{
    /// <summary>站点名称。</summary>
    public string? SiteName { get; init; }

    /// <summary>默认前台标题。</summary>
    public string? DefaultTitle { get; init; }

    /// <summary>默认站点描述。</summary>
    public string? Description { get; init; }

    /// <summary>公开前台根 URL。</summary>
    public string? PublicBaseUrl { get; init; }

    /// <summary>版权文案。</summary>
    public string? CopyrightNotice { get; init; }

    /// <summary>站点主要语言。</summary>
    public string? Language { get; init; }

    /// <summary>站点时区。</summary>
    public string? TimeZone { get; init; }

    /// <summary>默认前台 Theme id。</summary>
    public string? DefaultThemeId { get; init; }
}

/// <summary>保存在 site.yaml 的作者、社交链接、订阅及抓取设置。</summary>
public sealed record SiteExtendedSettings
{
    /// <summary>作者姓名。</summary>
    public string? AuthorName { get; init; }

    /// <summary>作者简介。</summary>
    public string? AuthorBio { get; init; }

    /// <summary>作者邮箱。</summary>
    public string? AuthorEmail { get; init; }

    /// <summary>作者头像地址。</summary>
    public string? AuthorAvatar { get; init; }

    /// <summary>社交平台及链接。</summary>
    public IReadOnlyList<SocialLink> Social { get; init; } = [];

    /// <summary>生成 RSS 订阅。</summary>
    public bool EnableRss { get; init; } = true;

    /// <summary>生成站点地图。</summary>
    public bool EnableSitemap { get; init; } = true;

    /// <summary>启用搜索。</summary>
    public bool EnableSearch { get; init; } = true;

    /// <summary>订阅条目数。</summary>
    public int FeedItemCount { get; init; } = 20;

    /// <summary>允许抓取的路径前缀。</summary>
    public IReadOnlyList<string> RobotsAllow { get; init; } = ["/"];

    /// <summary>禁止抓取的路径前缀。</summary>
    public IReadOnlyList<string> RobotsDisallow { get; init; } = [];
}
