using System.Globalization;
using System.Text;
using System.Xml;

using Bocchi.Generator.ContentGraph;
using Bocchi.Generator.Pipeline;
using Bocchi.Generator.Utilities;

namespace Bocchi.Generator.SiteArtifacts;

/// <summary>
/// 生成 <c>sitemap.xml</c>（XML Sitemap 0.9）。
/// </summary>
public static class SitemapXmlGenerator
{
    private const string Ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private const string XhtmlNs = "http://www.w3.org/1999/xhtml";
    private const string StageName = "WriteSiteArtifactsStage";

    public static (BuildArtifact Artifact, ReadOnlyMemory<byte> Bytes) Build(
        ContentGraph.ContentGraph graph, Func<string, DateTimeOffset?> sourceMtimeProvider)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(sourceMtimeProvider);

        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "  ",
            NewLineOnAttributes = false,
        };
        using (var writer = XmlWriter.Create(ms, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("urlset", Ns);
            writer.WriteAttributeString("xmlns", "xhtml", null, XhtmlNs);

            void WriteUrl(string siteRel, DateTimeOffset? lastMod, IReadOnlyList<GraphContentAlternate>? alternates = null)
            {
                writer.WriteStartElement("url", Ns);
                writer.WriteElementString("loc", Ns, SiteUrlResolver.Absolute(graph.Site.NormalizedBaseUrl, siteRel).AbsoluteUri);
                foreach (var alternate in alternates ?? [])
                {
                    writer.WriteStartElement("xhtml", "link", XhtmlNs);
                    writer.WriteAttributeString("rel", "alternate");
                    writer.WriteAttributeString("hreflang", alternate.Language);
                    writer.WriteAttributeString("href", SiteUrlResolver.Absolute(graph.Site.NormalizedBaseUrl, alternate.Url).AbsoluteUri);
                    writer.WriteEndElement();
                }

                if (lastMod is { } lm)
                {
                    writer.WriteElementString("lastmod", Ns, lm.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                }

                writer.WriteEndElement();
            }

            // 自定义首页由 Page 条目携带 lastmod 和语言链接。
            if (!graph.Pages.Any(page => page.SiteRelativeUrl == "/"))
            {
                WriteUrl("/", null);
            }
            WriteUrl("/posts/", null);
            WriteUrl("/works/", null);
            WriteUrl("/notes/", null);
            WriteUrl(SiteUrlResolver.FriendsUrl, null);

            foreach (var page in graph.Pages)
            {
                var mtime = sourceMtimeProvider(page.SourceRelativePath ?? $"pages/{page.Slug}");
                WriteUrl(page.SiteRelativeUrl, mtime, page.Localization.Alternates);
            }

            foreach (var post in graph.Posts)
            {
                var mtime = post.UpdatedAt ?? sourceMtimeProvider(post.SourceRelativePath ?? $"posts/{post.Year}/{post.Slug}")
                    ?? post.PublishedAt;
                WriteUrl(post.SiteRelativeUrl, mtime, post.Localization.Alternates);
            }

            foreach (var category in graph.PostCategories.FlattenDepthFirst().Concat(graph.WorkCategories.FlattenDepthFirst()))
            {
                WriteUrl(category.SiteRelativeUrl, null);
            }

            foreach (var work in graph.Works)
            {
                var mtime = sourceMtimeProvider(work.SourceRelativePath ?? $"works/{work.Year}/{work.Slug}");
                WriteUrl(work.SiteRelativeUrl, mtime, work.Localization.Alternates);
            }

            foreach (var note in graph.Notes)
            {
                var mtime = sourceMtimeProvider(note.SourceRelativePath ?? $"notes/{note.Id}") ?? note.PublishedAt;
                WriteUrl(note.SiteRelativeUrl, mtime);
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        var bytes = ms.ToArray();
        var sha = Sha256Hex.FromBytes(bytes);
        return (
            new BuildArtifact
            {
                Path = "/sitemap.xml",
                Kind = ArtifactKind.SiteArtifact,
                ContentType = "application/xml; charset=utf-8",
                SizeBytes = bytes.Length,
                Sha256 = sha,
                ProducedBy = StageName,
                Bytes = bytes,
            },
            bytes);
    }
}
