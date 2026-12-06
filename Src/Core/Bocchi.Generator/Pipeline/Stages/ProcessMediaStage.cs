using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Exceptions;
using Bocchi.Generator.Media;

namespace Bocchi.Generator.Pipeline.Stages;

/// <summary>准备媒体派生缓存并用产物尺寸和响应式 URL 丰富正文。</summary>
public sealed class ProcessMediaStage(MediaDerivativeProcessor processor) : IBuildStage
{
    public string Name => nameof(ProcessMediaStage);

    public async Task<bool> ExecuteAsync(BuildSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var graph = session.Graph ?? throw new BuildPipelineException($"{Name} 需要内容图。");
        if (graph.MediaAssets.Count == 0)
        {
            return true;
        }

        var assets = new List<MediaAsset>(graph.MediaAssets.Count);
        foreach (var asset in graph.MediaAssets)
        {
            session.CancellationToken.ThrowIfCancellationRequested();
            assets.Add(await processor.ProcessAsync(
                asset, message => session.Log(Name, BuildLogLevel.Warning, message), session.CancellationToken)
                .ConfigureAwait(false));
        }

        // Cover、Avatar 和 Media 沿用站点路径指向同一份资产表，Theme Input 统一补齐尺寸和变体。
        var byPath = MediaAsset.IndexBySitePath(assets);
        string Enhance(string html) => MediaHtmlEnhancer.Enhance(html, byPath);
        var posts = graph.Posts.Select(post => post with { BodyHtml = Enhance(post.BodyHtml) }).ToArray();
        var works = graph.Works.Select(work => work with { BodyHtml = Enhance(work.BodyHtml) }).ToArray();
        session.Graph = graph with
        {
            MediaAssets = assets,
            Posts = posts,
            Pages = graph.Pages.Select(page => page with { BodyHtml = Enhance(page.BodyHtml) }).ToArray(),
            Works = works,
            Notes = graph.Notes.Select(note => note with { BodyHtml = Enhance(note.BodyHtml) }).ToArray(),
            Indices = ContentGraphBuilder.BuildIndices(posts, works, graph.Site.Settings.FeedItemCount),
        };
        return true;
    }
}
