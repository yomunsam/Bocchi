using System.Text;
using System.Text.RegularExpressions;

namespace Bocchi.MediaMarkup;

/// <summary>按 HTML 标签和属性的边界改写媒体标记，保留原文、引号和空白。</summary>
internal static partial class HtmlMediaMarkup
{
    // 注释、声明、属性引号中的尖括号都不能产生图片标签。
    [GeneratedRegex("""<!--.*?(?:-->|\z)|<![^>]*>|<(?<closing>/)?(?<tag>[a-z][a-z0-9:_-]*)(?=[\s/>])(?<attrs>(?:[^<>"']|"[^"]*"|'[^']*')*)>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TokenRegex();

    [GeneratedRegex("""\s+(?<name>[^\s=/"'<>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'<>\x60]+)))?""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    internal static partial Regex AttributeRegex();

    /// <summary>只回调真实标签；原始文本元素及注释的内容原样复制。</summary>
    internal static string RewriteTags(string html, Func<Match, string> rewrite)
    {
        var result = new StringBuilder(html.Length);
        var offset = 0;
        var pattern = TokenRegex();
        for (var tag = pattern.Match(html); tag.Success; tag = pattern.Match(html, offset))
        {
            result.Append(html, offset, tag.Index - offset);
            var name = tag.Groups["tag"].Value;
            result.Append(name.Length == 0 ? tag.Value : rewrite(tag));
            offset = tag.Index + tag.Length;
            if (!tag.Groups["closing"].Success && IsRawTextTag(name))
            {
                var marker = "</" + name;
                var end = html.IndexOf(marker, offset, StringComparison.OrdinalIgnoreCase);
                while (end >= 0 && end + marker.Length < html.Length &&
                       html[end + marker.Length] != '>' && !char.IsWhiteSpace(html[end + marker.Length]))
                {
                    end = html.IndexOf(marker, end + marker.Length, StringComparison.OrdinalIgnoreCase);
                }
                if (end < 0) end = html.Length;
                result.Append(html, offset, end - offset);
                offset = end;
            }
        }
        return result.Append(html, offset, html.Length - offset).ToString();
    }

    private static bool IsRawTextTag(string name) => name.ToLowerInvariant() is
        "script" or "style" or "textarea" or "title" or "iframe" or "xmp" or "noembed" or "noframes";

    /// <summary>改写真正的 URL 属性和值，srcset 中每个候选地址独立处理。</summary>
    internal static string RewriteUrls(string html, Func<string, string> rewrite)
        => RewriteTags(html, tag =>
        {
            if (tag.Groups["closing"].Success) return tag.Value;
            var attrs = tag.Groups["attrs"];
            var rewritten = AttributeRegex().Replace(attrs.Value, attribute =>
            {
                var value = attribute.Groups["value"];
                if (!value.Success) return attribute.Value;
                var replacement = attribute.Groups["name"].Value.ToLowerInvariant() switch
                {
                    "src" or "href" or "poster" => rewrite(value.Value),
                    "srcset" => RewriteSrcset(value.Value, rewrite),
                    _ => value.Value,
                };
                var offset = value.Index - attribute.Index;
                return attribute.Value[..offset] + replacement + attribute.Value[(offset + value.Length)..];
            });
            return tag.Value[..(attrs.Index - tag.Index)] + rewritten + ">";
        });

    /// <summary>候选 URL 中可以包含逗号（例如 data URI）；只有结尾逗号或描述符后的逗号才分隔候选。</summary>
    private static string RewriteSrcset(string srcset, Func<string, string> rewrite)
    {
        var result = new StringBuilder(srcset.Length);
        var i = 0;
        while (i < srcset.Length)
        {
            while (i < srcset.Length && (char.IsWhiteSpace(srcset[i]) || srcset[i] == ',')) result.Append(srcset[i++]);
            var start = i;
            while (i < srcset.Length && !char.IsWhiteSpace(srcset[i])) i++;
            var end = i;
            while (end > start && srcset[end - 1] == ',') end--;
            if (end == start) continue;
            result.Append(rewrite(srcset[start..end]));
            if (end < i)
            {
                result.Append(srcset, end, i - end);
                continue;
            }
            var descriptors = i;
            while (i < srcset.Length && srcset[i] != ',') i++;
            result.Append(srcset, descriptors, i - descriptors);
        }
        return result.ToString();
    }
}
