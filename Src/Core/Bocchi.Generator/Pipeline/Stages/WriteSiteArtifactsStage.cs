using Bocchi.Generator.Exceptions;
using Bocchi.Generator.Theme;
using Bocchi.Generator.SiteArtifacts;
using Bocchi.Generator.Utilities;

namespace Bocchi.Generator.Pipeline.Stages;

/// <summary>生成 robots.txt / sitemap.xml / feed.xml / search-index.json / .nojekyll 并写到 Sink。</summary>
public sealed class WriteSiteArtifactsStage : IBuildStage
{
    /// <summary>.nojekyll 文件内容；保留换行以满足站点产物非空校验。</summary>
    private static readonly byte[] NoJekyllBytes = "\n"u8.ToArray();

    /// <summary>指纹与输出阶段共用的 sitemap 产物。</summary>
    private const string SitemapArtifactKey = "site-artifacts:sitemap";

    /// <summary>时间来源，传递给按时间生成的站点产物。</summary>
    private readonly TimeProvider _time;

    /// <summary>构造站点产物写入阶段。</summary>
    public WriteSiteArtifactsStage(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public string Name => nameof(WriteSiteArtifactsStage);

    /// <inheritdoc />
    public async Task<bool> ExecuteAsync(BuildSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Graph is null)
        {
            throw new BuildPipelineException($"{Name} 需要内容图。");
        }

        var graph = session.Graph;

        var (robotsArtifact, _) = RobotsTxtGenerator.Build(graph.Site);
        await ArtifactSinkHelper.WriteAsync(session, robotsArtifact).ConfigureAwait(false);

        await ArtifactSinkHelper.WriteAsync(session, CreateNoJekyllArtifact()).ConfigureAwait(false);

        if (graph.Site.Settings.EnableSitemap)
        {
            await ArtifactSinkHelper.WriteAsync(session, GetSitemapArtifact(session)).ConfigureAwait(false);
        }

        if (graph.Site.Settings.EnableRss)
        {
            var feedCount = session.Options.FeedItemCount ?? graph.Site.Settings.FeedItemCount;
            var (feedArtifact, _) = AtomFeedGenerator.Build(graph, _time.GetUtcNow(), feedCount);
            await ArtifactSinkHelper.WriteAsync(session, feedArtifact).ConfigureAwait(false);
        }

        // 与 ThemeContext 一致：主题 features.search ∧ 站点 enableSearch
        var loadedTheme = session.GetItem<LoadedTheme>(BuildSessionKeys.LoadedTheme);
        var themeSearch = loadedTheme?.Manifest.Features.Search == true;
        if (themeSearch && graph.Site.Settings.EnableSearch)
        {
            var (searchArtifact, _) = SearchIndexGenerator.Build(graph, _time.GetUtcNow());
            await ArtifactSinkHelper.WriteAsync(session, searchArtifact).ConfigureAwait(false);
        }

        session.Log(Name, BuildLogLevel.Info, "robots.txt / sitemap.xml / feed.xml / search-index.json / .nojekyll 已写入。");
        return true;
    }

    /// <summary>使用本次扫描中各语言版本的真实源路径生成 sitemap，并在会话内复用快照。</summary>
    internal static BuildArtifact GetSitemapArtifact(BuildSession session)
    {
        if (session.GetItem<BuildArtifact>(SitemapArtifactKey) is { } cached)
        {
            return cached;
        }

        var scan = session.Scan ?? throw new BuildPipelineException("生成 sitemap 前必须完成内容扫描。");
        var graph = session.Graph ?? throw new BuildPipelineException("生成 sitemap 前必须完成构图。");
        var locations = scan.Pages.Select(doc => doc.Location)
            .Concat(scan.Works.Select(doc => doc.Location))
            .Concat(scan.Posts.Select(doc => doc.Location))
            .Concat(scan.Notes.Select(doc => doc.Location))
            .ToDictionary(location => location.RelativePath, StringComparer.Ordinal);

        DateTimeOffset? ReadSourceMtime(string relativePath)
        {
            if (!locations.TryGetValue(relativePath, out var location))
            {
                return null;
            }

            var file = new FileInfo(location.AbsolutePath);
            return file.Exists ? file.LastWriteTimeUtc : null;
        }

        var (artifact, _) = SitemapXmlGenerator.Build(graph, ReadSourceMtime);
        session.SetItem(SitemapArtifactKey, artifact);
        return artifact;
    }

    /// <summary>生成 GitHub Pages 所需的 .nojekyll 标记文件；保留一个换行以通过站点产物非空校验。</summary>
    private BuildArtifact CreateNoJekyllArtifact()
        => new()
        {
            Path = "/.nojekyll",
            Kind = ArtifactKind.SiteArtifact,
            ContentType = "text/plain; charset=utf-8",
            SizeBytes = NoJekyllBytes.Length,
            Sha256 = Sha256Hex.FromBytes(NoJekyllBytes),
            ProducedBy = Name,
            Bytes = NoJekyllBytes,
        };
}
