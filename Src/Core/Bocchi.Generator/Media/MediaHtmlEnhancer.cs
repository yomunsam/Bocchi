using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Bocchi.Generator.ContentGraph;
using Bocchi.MediaMarkup;

namespace Bocchi.Generator.Media;

/// <summary>为正文中已登记的本地图片补充尺寸与派生候选，保留作者已有的图片属性和 picture。</summary>
internal static class MediaHtmlEnhancer
{
    internal static string Enhance(string html, IReadOnlyDictionary<string, MediaAsset> assetsBySitePath)
    {
        if (assetsBySitePath.Count == 0 || !html.Contains("<img", StringComparison.OrdinalIgnoreCase)) return html;
        var pictureDepth = 0;
        return HtmlMediaMarkup.RewriteTags(html, tag =>
        {
            var name = tag.Groups["tag"].Value;
            if (name.Equals("picture", StringComparison.OrdinalIgnoreCase))
            {
                pictureDepth = tag.Groups["closing"].Success ? Math.Max(0, pictureDepth - 1) : pictureDepth + 1;
                return tag.Value;
            }
            if (tag.Groups["closing"].Success || !name.Equals("img", StringComparison.OrdinalIgnoreCase)) return tag.Value;

            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match attribute in HtmlMediaMarkup.AttributeRegex().Matches(tag.Groups["attrs"].Value))
            {
                attributes.TryAdd(attribute.Groups["name"].Value, attribute.Groups["value"].Value);
            }
            var src = WebUtility.HtmlDecode(attributes.GetValueOrDefault("src"))?.Trim() ?? string.Empty;
            var suffix = src.IndexOfAny(['?', '#']);
            var path = suffix < 0 ? src : src[..suffix];
            if (!path.StartsWith("/media/", StringComparison.Ordinal) ||
                (!assetsBySitePath.TryGetValue(path, out var asset) && !assetsBySitePath.TryGetValue(Uri.UnescapeDataString(path), out asset)))
                return tag.Value;

            var added = new StringBuilder();
            void Add(string key, string value)
            {
                if (!attributes.ContainsKey(key)) added.Append(' ').Append(key).Append("=\"").Append(value).Append('"');
            }
            if (asset.Width is > 0 && asset.Height is > 0)
            {
                Add("width", asset.Width.Value.ToString(CultureInfo.InvariantCulture));
                Add("height", asset.Height.Value.ToString(CultureInfo.InvariantCulture));
            }
            Add("loading", "lazy");
            Add("decoding", "async");
            // 无引号的属性值以斜杠结尾时，斜杠是 URL 的一部分；只有独立的 /> 才是自闭合标记。
            var insertAt = tag.Length - 1;
            if (tag.Value.EndsWith("/>", StringComparison.Ordinal) &&
                (char.IsWhiteSpace(tag.Value[^3]) || tag.Value[^3] is '"' or '\''))
            {
                insertAt--;
            }
            var img = tag.Value.Insert(insertAt, added.ToString());
            if (pictureDepth > 0) return img;
            var candidates = asset.Variants.Where(v => v.Format.Equals("webp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.Width).Select(v => FormattableString.Invariant($"{v.Path} {v.Width}w"));
            var srcset = WebUtility.HtmlEncode(string.Join(", ", candidates));
            return srcset.Length == 0 ? img : $"<picture><source type=\"image/webp\" srcset=\"{srcset}\" sizes=\"(max-width: 760px) 100vw, 720px\">{img}</picture>";
        });
    }
}
