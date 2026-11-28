using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

using Bocchi.GeneratorContract;

namespace Bocchi.Theme.FluidStatic;

/// <summary>默认静态 Theme renderer 的页面级模型、站点模型和本地化文案模型组装。</summary>
public sealed partial class FluidStaticRenderer
{
    /// <summary>浏览器端语言切换需要同步的公共文案 key；Theme 私有 key 从当前 manifest 动态收集。</summary>
    private static readonly string[] CommonClientI18nKeys =
    [
        "menu.home",
        "menu.posts",
        "menu.works",
        "menu.notes",
        "menu.friends",
        "common.language",
        "common.appearance",
        "common.openMenu",
        "common.appearanceAuto",
        "common.appearanceLight",
        "common.appearanceDark",
        "content.translationNotice",
        "content.viewOriginal",
        "content.time.writtenAt",
        "content.time.updatedAt",
        "content.time.authorTimeZone",
        "content.time.readerTime",
        "common.previous",
        "common.next",
        "common.backHome",
    ];

    /// <summary>创建列表页通用模板模型。</summary>
    private static Dictionary<string, object?> CreateListingModel(
        SiteInfo site,
        FluidStaticTextResolver text,
        IReadOnlyDictionary<string, object?> theme,
        string title,
        string titleKey,
        string currentPath,
        string description,
        Dictionary<string, object?>[] items)
    {
        var model = CreatePageModel(site, text, theme, title, currentPath);
        model["hero"] = CreateHeroModel(title, description, titleKey);
        model["items"] = items;
        model["hasItems"] = items.Length > 0;
        model["itemCount"] = items.Length;
        return model;
    }

    /// <summary>创建所有页面共享的模板模型。</summary>
    private static Dictionary<string, object?> CreatePageModel(
        SiteInfo site,
        FluidStaticTextResolver text,
        IReadOnlyDictionary<string, object?> theme,
        string title,
        string currentPath,
        JsonElement? contentItem = null)
    {
        var fullTitle = string.Equals(title, text.Get("menu.home"), StringComparison.Ordinal) ? site.DefaultTitle : $"{title} · {site.Title}";
        var pageDirectory = GetPageDirectory(ToOutputPath(currentPath));
        var languageHrefsJson = MapPageLanguageHrefsJson(contentItem, pageDirectory);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["site"] = CreateSiteModel(site),
            ["theme"] = theme,
            ["runtime"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["scriptUrl"] = "/_bocchi/fluid-static-v1.js",
            },
            ["text"] = CreateTextModel(text),
            ["localization"] = CreateLocalizationModel(text, site.Navigation, site.ConfigText),
            ["page"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["title"] = title,
                ["fullTitle"] = fullTitle,
                ["currentPath"] = currentPath,
                ["canonicalUrl"] = GetPageCanonicalUrl(site, currentPath, contentItem),
                ["alternates"] = GetPageAlternates(contentItem).ToArray(),
                ["languageHrefsJson"] = languageHrefsJson,
                ["hasLanguageHrefs"] = !string.IsNullOrWhiteSpace(languageHrefsJson),
            },
            ["navigation"] = CreateNavigationModel(currentPath, site.Navigation),
        };
    }

    /// <summary>创建公开给模板的 Theme 身份与完整有效配置模型；身份只信任已解析的 manifest。</summary>
    private static IReadOnlyDictionary<string, object?> CreateThemeModel(ThemeManifest manifest, JsonElement themeContext)
    {
        var config = TryGetPath(themeContext, ["theme", "config"]);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = manifest.Id,
            ["name"] = manifest.Name,
            ["version"] = manifest.Version,
            ["config"] = config is null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : ToTemplateValue(config.Value),
        };
    }

    /// <summary>把任意 JSON 配置递归转换为 Fluid 可直接访问的字典、数组和标量。</summary>
    private static object? ToTemplateValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(
                property => property.Name,
                property => ToTemplateValue(property.Value),
                StringComparer.Ordinal),
            JsonValueKind.Array => value.EnumerateArray().Select(ToTemplateValue).ToArray(),
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => null,
        };
    }

    /// <summary>读取 Generator 给出的 canonical URL；列表页等非内容页使用站点 baseUrl 兜底。</summary>
    private static string GetPageCanonicalUrl(SiteInfo site, string currentPath, JsonElement? contentItem)
    {
        if (contentItem is { } item)
        {
            var canonicalUrl = GetString(item, "canonicalUrl");
            if (!string.IsNullOrWhiteSpace(canonicalUrl))
            {
                return canonicalUrl;
            }
        }

        return ToAbsoluteUrl(site.BaseUrl, currentPath);
    }

    /// <summary>读取 Generator 预先计算的 hreflang 关系；Theme 只负责原样输出。</summary>
    private static IEnumerable<Dictionary<string, object?>> GetPageAlternates(JsonElement? contentItem)
    {
        if (contentItem is not { } item ||
            !item.TryGetProperty("localization", out var localization) ||
            localization.ValueKind != JsonValueKind.Object ||
            !localization.TryGetProperty("alternates", out var alternates) ||
            alternates.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var alternate in alternates.EnumerateArray().Where(alternate => alternate.ValueKind == JsonValueKind.Object))
        {
            var hreflang = GetString(alternate, "hreflang", GetString(alternate, "language"));
            var href = GetString(alternate, "href");
            if (string.IsNullOrWhiteSpace(hreflang) || string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            yield return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["hreflang"] = hreflang,
                ["href"] = href,
            };
        }
    }

    /// <summary>把当前内容页的语言 URL 事实暴露给全局语言菜单，切换语言时直接跳到对应 variant。</summary>
    private static string MapPageLanguageHrefsJson(JsonElement? contentItem, string pageDirectory)
    {
        if (contentItem is not { } item ||
            !item.TryGetProperty("localization", out var localization) ||
            localization.ValueKind != JsonValueKind.Object ||
            !localization.TryGetProperty("alternates", out var alternates) ||
            alternates.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var values = alternates
            .EnumerateArray()
            .Where(alternate => alternate.ValueKind == JsonValueKind.Object)
            .Select(alternate =>
            {
                var language = GetString(alternate, "language", GetString(alternate, "hreflang"));
                var siteRelativeUrl = GetString(alternate, "siteRelativeUrl");
                return new { Language = language, Url = siteRelativeUrl };
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Language) && !string.IsNullOrWhiteSpace(item.Url))
            .GroupBy(item => item.Language, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => ToPageRelativeUrl(pageDirectory, group.First().Url),
                StringComparer.OrdinalIgnoreCase);
        return values.Count > 1 ? JsonSerializer.Serialize(values) : string.Empty;
    }

    /// <summary>把站点根相对路径拼成绝对 URL；baseUrl 缺失或非法时保留相对路径，避免构建失败。</summary>
    private static string ToAbsoluteUrl(string baseUrl, string siteRelativeUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            return string.IsNullOrWhiteSpace(siteRelativeUrl) ? "/" : siteRelativeUrl;
        }

        var normalizedBase = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        var trimmed = siteRelativeUrl.StartsWith('/') ? siteRelativeUrl[1..] : siteRelativeUrl;
        return new Uri(normalizedBase, trimmed).AbsoluteUri;
    }

    /// <summary>创建布局层使用的站点模型。</summary>
    private static Dictionary<string, object?> CreateSiteModel(SiteInfo site)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["title"] = site.Title,
            ["defaultTitle"] = site.DefaultTitle,
            ["description"] = site.DescriptionOrFallback,
            ["language"] = site.Language,
            ["baseUrl"] = site.BaseUrl,
            ["copyrightNotice"] = site.CopyrightNotice,
            ["authorName"] = site.AuthorName,
            ["authorTimeZone"] = site.AuthorTimeZone,
            ["enableSearch"] = site.EnableSearch,
            ["generatedYear"] = site.GeneratedYear,
        };
    }

    /// <summary>创建顶栏和移动端导航使用的链接模型，保留 Menu tree 的嵌套结构。</summary>
    private static Dictionary<string, object?>[] CreateNavigationModel(string currentPath, JsonElement[] navigation)
    {
        var pageDirectory = GetPageDirectory(ToOutputPath(currentPath));
        return navigation.Select(item => CreateNavigationItem(item, currentPath, pageDirectory)).ToArray();
    }

    /// <summary>创建单个导航链接模型并递归标记当前页。</summary>
    private static Dictionary<string, object?> CreateNavigationItem(JsonElement item, string currentPath, string pageDirectory)
    {
        var defaultHref = GetString(item, "href");
        var href = ResolveCurrentNavigationHref(item, currentPath) ?? defaultHref;
        var hasHref = !string.IsNullOrWhiteSpace(href);
        var languageHrefsJson = MapNavigationLanguageHrefsJson(item, pageDirectory);
        var children = item.TryGetProperty("children", out var childArray) && childArray.ValueKind == JsonValueKind.Array
            ? childArray.EnumerateArray().Select(child => CreateNavigationItem(child, currentPath, pageDirectory)).ToArray()
            : [];
        var current = IsCurrentNavigationHref(defaultHref, currentPath) ||
            IsCurrentNavigationLanguageHref(item, currentPath) ||
            children.Any(child => child.TryGetValue("current", out var childCurrent) && childCurrent is true);
        var model = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["href"] = hasHref ? href : null,
            ["hasHref"] = hasHref,
            ["languageHrefsJson"] = languageHrefsJson,
            ["hasLanguageHrefs"] = !string.IsNullOrWhiteSpace(languageHrefsJson),
            ["i18nKey"] = ReadNavigationI18nKey(item),
            ["label"] = GetString(item, "label"),
            ["current"] = current,
            ["children"] = children,
            ["hasChildren"] = children.Length > 0,
        };
        model["childrenHtml"] = RenderNavigationChildrenHtml(children, mobile: false);
        model["mobileChildrenHtml"] = RenderNavigationChildrenHtml(children, mobile: true);
        return model;
    }

    /// <summary>当当前页命中某个语言 variant 时，导航默认 href 也指向这个 variant，而不是固定回主语言。</summary>
    private static string? ResolveCurrentNavigationHref(JsonElement item, string currentPath)
    {
        if (!item.TryGetProperty("languageHrefs", out var languageHrefs) || languageHrefs.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in languageHrefs.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String &&
                IsCurrentNavigationHref(property.Value.GetString() ?? string.Empty, currentPath))
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    /// <summary>判断导航节点是否通过任一语言 URL 命中当前页。</summary>
    private static bool IsCurrentNavigationLanguageHref(JsonElement item, string currentPath)
    {
        if (!item.TryGetProperty("languageHrefs", out var languageHrefs) || languageHrefs.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return languageHrefs
            .EnumerateObject()
            .Any(property => property.Value.ValueKind == JsonValueKind.String &&
                IsCurrentNavigationHref(property.Value.GetString() ?? string.Empty, currentPath));
    }

    /// <summary>导航 active 判断沿用原有 section 前缀语义，同时支持多语言 variant URL。</summary>
    private static bool IsCurrentNavigationHref(string href, string currentPath)
        => !string.IsNullOrWhiteSpace(href) &&
            (string.Equals(href, currentPath, StringComparison.Ordinal) ||
                href != "/" && currentPath.StartsWith(href, StringComparison.Ordinal));

    /// <summary>读取 Generator 解析好的 Page variant URL 映射，供前端语言上下文切换导航 href。</summary>
    private static string MapNavigationLanguageHrefsJson(JsonElement item, string pageDirectory)
    {
        if (!item.TryGetProperty("languageHrefs", out var languageHrefs) || languageHrefs.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var values = languageHrefs
            .EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            .ToDictionary(
                property => property.Name,
                property => ToPageRelativeUrl(pageDirectory, property.Value.GetString()!),
                StringComparer.OrdinalIgnoreCase);
        return values.Count == 0 ? string.Empty : JsonSerializer.Serialize(values);
    }

    private static string? ReadNavigationI18nKey(JsonElement item)
    {
        var key = item.TryGetProperty("labelI18n", out var i18n) && i18n.ValueKind == JsonValueKind.Object
            ? GetString(i18n, "key")
            : string.Empty;
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    /// <summary>把嵌套 Menu 子树预渲染为 HTML，避免模板系统依赖递归 include。</summary>
    private static string RenderNavigationChildrenHtml(Dictionary<string, object?>[] children, bool mobile)
    {
        if (children.Length == 0)
        {
            return string.Empty;
        }

        var listClass = mobile ? "mobile-nav__children" : "nav__children";
        var itemClass = mobile ? "mobile-nav__item" : "nav__item";
        var builder = new StringBuilder();
        builder.Append("<ul class=\"").Append(listClass).Append("\">");
        foreach (var child in children)
        {
            var href = child.TryGetValue("href", out var hrefValue) ? hrefValue?.ToString() ?? string.Empty : string.Empty;
            var hasHref = !string.IsNullOrWhiteSpace(href);
            var label = child.TryGetValue("label", out var labelValue) ? labelValue?.ToString() ?? string.Empty : string.Empty;
            var i18nKey = child.TryGetValue("i18nKey", out var keyValue) ? keyValue?.ToString() ?? string.Empty : string.Empty;
            var languageHrefsJson = child.TryGetValue("languageHrefsJson", out var languageHrefValue)
                ? languageHrefValue?.ToString() ?? string.Empty
                : string.Empty;
            var current = child.TryGetValue("current", out var currentValue) && currentValue is true;
            var nestedHtml = child.TryGetValue(mobile ? "mobileChildrenHtml" : "childrenHtml", out var htmlValue)
                ? htmlValue?.ToString() ?? string.Empty
                : string.Empty;
            builder.Append("<li class=\"").Append(itemClass).Append("\">");
            if (hasHref)
            {
                builder.Append("<a href=\"")
                    .Append(WebUtility.HtmlEncode(href))
                    .Append('"');
                if (current)
                {
                    builder.Append(" aria-current=\"page\"");
                }

                AppendI18nAttribute(builder, i18nKey);
                AppendLanguageHrefsAttribute(builder, languageHrefsJson);
                builder.Append('>')
                    .Append(WebUtility.HtmlEncode(label))
                    .Append("</a>");
            }
            else
            {
                builder.Append("<span class=\"").Append(mobile ? "mobile-nav__label" : "nav__label").Append('"');
                AppendI18nAttribute(builder, i18nKey);
                builder.Append('>')
                    .Append(WebUtility.HtmlEncode(label))
                    .Append("</span>");
            }

            builder
                .Append(nestedHtml)
                .Append("</li>");
        }

        builder.Append("</ul>");
        return builder.ToString();
    }

    private static void AppendI18nAttribute(StringBuilder builder, string i18nKey)
    {
        if (!string.IsNullOrWhiteSpace(i18nKey))
        {
            builder.Append(" data-bocchi-i18n=\"").Append(WebUtility.HtmlEncode(i18nKey)).Append('"');
        }
    }

    /// <summary>把导航多语言 URL 映射写入 data attribute，浏览器端只按这个事实切 href。</summary>
    private static void AppendLanguageHrefsAttribute(StringBuilder builder, string languageHrefsJson)
    {
        if (!string.IsNullOrWhiteSpace(languageHrefsJson))
        {
            builder.Append(" data-bocchi-nav-hrefs=\"")
                .Append(WebUtility.HtmlEncode(languageHrefsJson))
                .Append('"');
        }
    }

    /// <summary>创建页面 Hero 模型。</summary>
    private static Dictionary<string, object?> CreateHeroModel(string title, string description, string? titleKey = null)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["title"] = title,
            ["titleKey"] = titleKey ?? string.Empty,
            ["description"] = description,
        };
    }

    /// <summary>读取 Theme 配置中的多语言文本对象；非对象值被当作当前语言的单值配置处理。</summary>
    private static Dictionary<string, string> ReadLocalizedTextConfig(JsonElement context, IReadOnlyList<string> path)
    {
        var value = TryGetPath(context, path);
        if (value is not { } element)
        {
            return [];
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            return string.IsNullOrWhiteSpace(raw) ? [] : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [""] = raw,
            };
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return element.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(
                property => property.Name.Trim(),
                property => property.Value.GetString()!,
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>读取 Theme 配置中的多语言文本列表对象；每个语言值必须是字符串数组。</summary>
    private static Dictionary<string, string[]> ReadLocalizedTextListConfig(JsonElement context, IReadOnlyList<string> path)
    {
        var value = TryGetPath(context, path);
        if (value is not { ValueKind: JsonValueKind.Object } element)
        {
            return [];
        }

        return element.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.Array)
            .Select(property => new KeyValuePair<string, string[]>(
                property.Name.Trim(),
                property.Value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!)
                    .ToArray()))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>创建模板中用短属性名访问的前台文案模型，避免 Fluid 解析带点号的 i18n key。</summary>
    private static Dictionary<string, object?> CreateTextModel(FluidStaticTextResolver text)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["homeFriends"] = text.Get("menu.friends"),
            ["openMenu"] = text.Get("common.openMenu"),
            ["languageLabel"] = text.Get("common.language"),
            ["appearanceLabel"] = text.Get("common.appearance"),
            ["appearanceAuto"] = text.Get("common.appearanceAuto"),
            ["appearanceLight"] = text.Get("common.appearanceLight"),
            ["appearanceDark"] = text.Get("common.appearanceDark"),
            ["translationNotice"] = text.Get("content.translationNotice"),
            ["viewOriginal"] = text.Get("content.viewOriginal"),
            ["timeWrittenAt"] = text.Get("content.time.writtenAt"),
            ["timeUpdatedAt"] = text.Get("content.time.updatedAt"),
            ["timeAuthorTimeZone"] = text.Get("content.time.authorTimeZone"),
            ["timeReaderTime"] = text.Get("content.time.readerTime"),
            ["previous"] = text.Get("common.previous"),
            ["next"] = text.Get("common.next"),
            ["backHome"] = text.Get("common.backHome"),
        };
    }

    /// <summary>创建模板可访问的站点本地化模型；默认 Theme 目前只展示当前语言，路径切换留给内容多语言页生成。</summary>
    private static Dictionary<string, object?> CreateLocalizationModel(
        FluidStaticTextResolver text,
        JsonElement[]? navigation = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? extraText = null)
    {
        var currentLanguage = text.EnabledLanguages.FirstOrDefault(
            language => string.Equals(language.Code, text.CurrentLanguage, StringComparison.OrdinalIgnoreCase));
        var clientKeys = CommonClientI18nKeys.Concat(text.ThemeKeys);
        if (navigation is not null)
        {
            clientKeys = clientKeys.Concat(EnumerateNavigationI18nKeys(navigation));
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["currentLanguage"] = text.CurrentLanguage,
            ["currentLanguageName"] = currentLanguage?.NativeName ?? currentLanguage?.EnglishName ?? text.CurrentLanguage,
            ["primaryLanguage"] = text.PrimaryLanguage,
            ["textJson"] = text.BuildClientJson(clientKeys, extraText),
            ["languages"] = text.EnabledLanguages
                .Select(language => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = language.Code,
                    ["nativeName"] = language.NativeName,
                    ["englishName"] = language.EnglishName,
                })
                .ToArray(),
            ["hasMultipleLanguages"] = text.EnabledLanguages.Length > 1,
        };
    }

    /// <summary>收集 Menu tree 中的动态 i18n key，确保浏览器语言切换能更新用户自定义菜单文案。</summary>
    private static IEnumerable<string> EnumerateNavigationI18nKeys(IEnumerable<JsonElement> navigation)
    {
        foreach (var item in navigation)
        {
            var key = ReadNavigationI18nKey(item);
            if (!string.IsNullOrWhiteSpace(key))
            {
                yield return key;
            }

            if (item.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var childKey in EnumerateNavigationI18nKeys(children.EnumerateArray()))
                {
                    yield return childKey;
                }
            }
        }
    }

    /// <summary>过滤发布内容；预览构建可以通过 includeDrafts 纳入草稿。</summary>
    private static IEnumerable<JsonElement> FilterVisible(IEnumerable<JsonElement> items, bool includeDrafts)
        => items.Where(item => includeDrafts || string.Equals(GetString(item, "status"), "published", StringComparison.OrdinalIgnoreCase));

    /// <summary>获取前一条内容。</summary>
    private static JsonElement? Previous(JsonElement[] items, int index)
        => index > 0 ? items[index - 1] : null;

    /// <summary>获取后一条内容。</summary>
    private static JsonElement? Next(JsonElement[] items, int index)
        => index + 1 < items.Length ? items[index + 1] : null;

    /// <summary>读取内容标题。</summary>
    private static string GetTitle(JsonElement item)
        => GetString(item, "title", GetString(item, "name", GetString(item, "excerpt", "Untitled")));

    /// <summary>读取内容摘要。</summary>
    private static string GetSummary(JsonElement item)
        => GetString(item, "summary", GetString(item, "description", GetString(item, "excerpt")));

    /// <summary>读取排序字段。</summary>
    private static int GetOrder(JsonElement item)
        => item.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.Number ? order.GetInt32() : 0;

    /// <summary>读取内容发布时间或更新时间。</summary>
    private static DateTimeOffset? GetContentDate(JsonElement item)
    {
        foreach (var key in new[] { "publishedAt", "updatedAt" })
        {
            var raw = GetString(item, key);
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>读取内容的 canonical 站点根相对 URL。</summary>
    private static string GetContentUrl(JsonElement item) => GetString(item, "siteRelativeUrl");

    /// <summary>读取字符串属性。</summary>
    private static string GetString(JsonElement item, string key, string fallback = "")
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;

    /// <summary>读取字符串数组属性。</summary>
    private static IEnumerable<string> GetStringArray(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? string.Empty)
            : [];

    /// <summary>读取配置中的布尔值；缺失时使用 Theme schema 定义的默认语义。</summary>
    private static bool GetConfigBool(JsonElement root, string[] path, bool fallback)
    {
        var value = TryGetPath(root, path);
        return value?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    /// <summary>按路径读取嵌套 JSON 值。</summary>
    private static JsonElement? TryGetPath(JsonElement root, IReadOnlyList<string> path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>格式化年月。</summary>
    private static string FormatYearMonth(DateTimeOffset? value)
        => value?.ToString("yyyy - MM", CultureInfo.InvariantCulture) ?? "undated";

    /// <summary>格式化详情页日期。</summary>
    private static string FormatDate(DateTimeOffset? value, string timeZone)
        => value is null ? string.Empty : $"{value.Value:yyyy-MM-dd} {timeZone}";

    /// <summary>默认 Theme 输入集合。</summary>
    private sealed record ThemeInputSet(
        JsonElement ThemeContext,
        JsonElement[] Navigation,
        JsonElement[] PostCategories,
        JsonElement[] WorkCategories,
        JsonElement[] Posts,
        JsonElement[] Pages,
        JsonElement[] Works,
        JsonElement[] Notes,
        JsonElement[] Friends)
    {
        /// <summary>当前构建是否包含草稿。</summary>
        public bool IncludeDrafts => TryGetPath(ThemeContext, ["build", "includeDrafts"])?.ValueKind == JsonValueKind.True;
    }

    /// <summary>布局层常用站点信息。</summary>
    private sealed record SiteInfo
    {
        /// <summary>按 schema 白名单收集的客户端配置文案。</summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ConfigText { get; init; } = new Dictionary<string, IReadOnlyDictionary<string, string>>();

        /// <summary>站点标题。</summary>
        public required string Title { get; init; }

        /// <summary>首页和无专用标题页面使用的默认标题。</summary>
        public required string DefaultTitle { get; init; }

        /// <summary>站点描述；缺失时会使用作者 fallback。</summary>
        public required string DescriptionOrFallback { get; init; }

        /// <summary>HTML lang 使用的语言代码。</summary>
        public required string Language { get; init; }

        /// <summary>站点基础 URL。</summary>
        public required string BaseUrl { get; init; }

        /// <summary>前台 footer 使用的版权文案。</summary>
        public required string CopyrightNotice { get; init; }

        /// <summary>作者展示名。</summary>
        public required string AuthorName { get; init; }

        /// <summary>作者时区。</summary>
        public required string AuthorTimeZone { get; init; }

        /// <summary>是否启用前台静态搜索（theme features.search ∧ site enableSearch）。</summary>
        public bool EnableSearch { get; init; }

        /// <summary>前台 primary menu tree。</summary>
        public JsonElement[] Navigation { get; init; } = [];

        /// <summary>构建时间对应年份，用于 footer。</summary>
        public required int GeneratedYear { get; init; }

        /// <summary>从 theme-context.json 的 data 节点创建站点信息。</summary>
        public static SiteInfo From(JsonElement context, string currentLanguage)
        {
            var title = TryGetPath(context, ["site", "title"])?.GetString() ?? "My Site";
            var defaultTitle = TryGetPath(context, ["site", "defaultTitle"])?.GetString();
            var description = TryGetPath(context, ["site", "description"])?.GetString();
            var baseUrl = TryGetPath(context, ["site", "baseUrl"])?.GetString() ?? "/";
            var copyright = TryGetPath(context, ["site", "copyrightNotice"])?.GetString();
            var author = TryGetPath(context, ["author", "displayName"])?.GetString()
                ?? TryGetPath(context, ["author", "name"])?.GetString()
                ?? "Anonymous";
            var timeZone = TryGetPath(context, ["author", "timeZone"])?.GetString()
                ?? TryGetPath(context, ["site", "timeZone"])?.GetString()
                ?? "UTC";
            var enableSearch = GetConfigBool(context, ["features", "search"], false);
            var generatedAtRaw = TryGetPath(context, ["build", "generatedAt"])?.GetString();
            var generatedYear = DateTimeOffset.TryParse(generatedAtRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var generatedAt)
                ? generatedAt.Year
                : DateTimeOffset.UtcNow.Year;

            return new SiteInfo
            {
                Title = title,
                DefaultTitle = string.IsNullOrWhiteSpace(defaultTitle) ? title : defaultTitle!,
                DescriptionOrFallback = string.IsNullOrWhiteSpace(description) ? $"A personal site by {author}." : description!,
                Language = string.IsNullOrWhiteSpace(currentLanguage) ? "zh-CN" : currentLanguage,
                BaseUrl = baseUrl,
                CopyrightNotice = string.IsNullOrWhiteSpace(copyright) ? $"{title} · {generatedYear}" : copyright!,
                AuthorName = author,
                AuthorTimeZone = timeZone,
                EnableSearch = enableSearch,
                GeneratedYear = generatedYear,
            };
        }
    }
}
