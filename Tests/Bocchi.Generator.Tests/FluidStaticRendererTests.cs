using System.Text.Json;

using Bocchi.GeneratorContract;
using Bocchi.Theme.FluidStatic;

namespace Bocchi.Generator.Tests;

/// <summary>默认静态 Theme renderer 的窄集成测试，直接喂 Theme Contract 输入以保护模板模型和输出写入边界。</summary>
public sealed class FluidStaticRendererTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>缺少标准模板时必须报告当前 Theme 自身不完整，不能从内置 Theme 资源静默补齐。</summary>
    [Fact]
    public async Task RenderAsync_WhenRequiredTemplateIsMissing_FailsWithoutBuiltInFallback()
    {
        var act = () => RenderIndexAsync(
            CreateThemeContext(),
            configureTheme: themeRoot => File.Delete(Path.Combine(themeRoot, "templates", "pages", "posts.liquid")));

        await act.Should().ThrowAsync<FluidStaticException>()
            .WithMessage("*Fluid Static Theme 缺少必需模板 'templates/pages/posts.liquid'*");
    }

    /// <summary>中文网页字体：留空或不是完整 https 网址时 head 里没有任何外部字体请求。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/css,body{}")]
    [InlineData("http://fonts.example/cjk.css")]
    [InlineData("/assets/cjk.css")]
    [InlineData("https://fonts.example/a b.css")]
    public async Task RenderAsync_WithoutValidCjkFontUrl_AddsNoExternalFontLinks(string? url)
    {
        var html = await RenderIndexAsync(CreateThemeContext(themeConfig: CreateCjkFontConfig(url)));

        html.Should().NotContain("data-cjk-webfont");
        html.Should().NotContain("preconnect");
        html.Should().NotContain("onload=");
        html.Should().NotContain("<noscript>");
        html.Should().NotContain("fonts.example");
        html.Should().NotContain("javascript:");
    }

    /// <summary>中文网页字体：完整 https 网址按属性转义输出，样式表不阻塞渲染。</summary>
    [Fact]
    public async Task RenderAsync_WithCjkFontUrl_AddsEscapedNonBlockingStylesheet()
    {
        const string url = "https://fonts.example/css2?family=Noto+Serif+SC:wght@500&display=swap&x=\"><script>alert(1)</script>";

        var html = await RenderIndexAsync(CreateThemeContext(themeConfig: CreateCjkFontConfig(url)));

        html.Should().Contain("data-cjk-webfont");
        html.Should().Contain("<link rel=\"preconnect\" href=\"https://fonts.example\">");
        // HtmlEncoder 会把 + 写成 &#x2B;，浏览器解析属性时还原
        html.Should().Contain("href=\"https://fonts.example/css2?family=Noto&#x2B;Serif&#x2B;SC:wght@500&amp;display=swap&amp;x=&quot;&gt;&lt;script&gt;alert(1)&lt;/script&gt;\" media=\"print\" onload=\"this.media='all'\"");
        html.Should().Contain("<noscript><link rel=\"stylesheet\" href=\"https://fonts.example/css2?");
        html.Should().NotContain("<script>alert(1)</script>");
    }

    private static Dictionary<string, object?> CreateCjkFontConfig(string? url)
        => new(StringComparer.Ordinal)
        {
            ["visual"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["accentColor"] = "#E85D3A",
                ["cjkFontStylesheetUrl"] = url,
            },
        };

    /// <summary>验证公共 Fluid Static model 暴露当前 Theme 身份与任意 config 字段，不依赖默认 Theme 的固定 schema。</summary>
    [Fact]
    public async Task RenderAsync_ExposesActiveThemeIdentityAndArbitraryConfig()
    {
        var config = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["custom"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cardLabel"] = "Cozy card",
            },
        };
        var manifest = CreateManifest("cozy", "Cozy", "2.3.4");

        var html = await RenderIndexAsync(
            CreateThemeContext(themeId: manifest.Id, themeConfig: config),
            manifest: manifest,
            configureTheme: themeRoot => File.WriteAllText(
                Path.Combine(themeRoot, "templates", "pages", "index.liquid"),
                "{{ theme.id }}|{{ theme.name }}|{{ theme.version }}|{{ theme.config.custom.cardLabel }}"));

        html.Should().Contain("cozy|Cozy|2.3.4|Cozy card");
    }

    /// <summary>独立第三方主题能使用自定义字段、安全过滤器和不同长度的语言列表。</summary>
    [Fact]
    public async Task RenderAsync_RendersIndependentSchemaDrivenThemeAndWorkCategory()
    {
        var manifest = CreateManifest("custom-demo", "Demo", "1.0");
        var context = CreateThemeContext(themeId: manifest.Id, includeEnglish: true,
            themeI18nKeys: [CreateThemeI18nKey("theme.custom-demo.intro", ("en-US", "Demo intro"))],
            themeConfig: new Dictionary<string, object?>
            {
                ["brand"] = new { accent = "red; background:url(evil)" },
                ["secret"] = "undisclosed-value",
                ["hero"] = new
                {
                    headline = new Dictionary<string, string> { ["en-US"] = "[color=accent]Title[/color]<script>alert(1)</script>" },
                    tags = new Dictionary<string, string[]> { ["zh-CN"] = ["One"], ["en-US"] = ["First", "Second"] },
                },
            });

        var html = await RenderIndexAsync(context, manifest: manifest, useDefaultTheme: false, configureTheme: root =>
        {
            var templates = Path.Combine(root, "templates");
            Directory.CreateDirectory(Path.Combine(templates, "layouts"));
            Directory.CreateDirectory(Path.Combine(templates, "pages"));
            File.WriteAllText(Path.Combine(templates, "layouts", "base.liquid"),
                """<script id="bocchi-i18n-data">{{ localization.textJson | html }}</script>{{ content | html }}""");
            foreach (var page in new[] { "posts", "works", "notes", "friends", "standalone-page", "404" })
                File.WriteAllText(Path.Combine(templates, "pages", page + ".liquid"), "{{ hero.title }}|{{ items.size }}|{{ featuredWork.title }}");
            File.WriteAllText(Path.Combine(templates, "pages", "article.liquid"),
                """<a href="{{ item.categoryUrl }}">{{ item.categorySlug }}</a>""");
            File.WriteAllText(Path.Combine(templates, "pages", "index.liquid"), """
                {{ 'theme.custom-demo.intro' | t }}|{{ theme.config.brand.accent | safe_css_color: '#abc' }}|{{ 'bad' | safe_css_color: 'bad;' }}|
                {{ 'javascript:alert(1)' | url_origin }}|{{ 'http://insecure.example/f.css' | url_origin }}|{{ 'https://secure.example:8443/f.css' | url_origin }}|
                {{ theme.config.hero.headline | localize | inline_color }}
                {% assign tags = theme.config.hero.tags | localize %}{% for tag in tags %}<i>{{ tag }}</i>{% endfor %}
                <b>{{ works.size }}|{{ workCategories.size }}</b>
                """);
            File.WriteAllText(Path.Combine(root, "config-schema.json"), """
                {"groups":[{"fields":[{"key":"brand.accent","type":"string"},{"key":"hero.headline","type":"localizedText","textFormat":"inlineColor"}]},
                           {"fields":[{"key":"hero.tags","type":"localizedTextList"}]}]}
                """);
        }, configureInput: async input =>
        {
            await WriteEnvelopeAsync(input, "posts.json", new[]
            {
                new { title = "Tool notes", status = "published", categorySlug = "tools", siteRelativeUrl = "/en-US/posts/a/" },
            });
            await WriteEnvelopeAsync(input, "work-categories.json", new[] { new { name = "Tools", slug = "tools", siteRelativeUrl = "/works/categories/tools/" } });
            await WriteEnvelopeAsync(input, "works.json", new[]
            {
                new { title = "Tool A", status = "published", categorySlug = "tools", siteRelativeUrl = "/en-US/works/a/" },
                new { title = "Other", status = "published", categorySlug = "other", siteRelativeUrl = "/works/b/" },
            });
        }, inspectOutput: output =>
        {
            var category = File.ReadAllText(Path.Combine(output, "works/categories/tools/index.html"));
            category.Should().Contain("Tools|1|Tool A");
            category.Should().NotContain("Other");
            foreach (var section in new[] { "works", "posts" })
            {
                var detail = File.ReadAllText(Path.Combine(output, $"en-US/{section}/a/index.html"));
                detail.Should().Contain($"<a href=\"../../../{section}/categories/tools/\">tools</a>");
            }
        });

        html.Should().Contain("Demo intro|#abc|#E85D3A|").And.Contain("||https://secure.example:8443|");
        html.Should().Contain("""<span style="color:var(--accent)">Title</span>&lt;script&gt;alert(1)&lt;/script&gt;""");
        html.Should().Contain("<i>One</i>").And.Contain("<b>2|1</b>").And.NotContain("undisclosed-value");
        var client = ReadClientI18nText(html);
        client.GetProperty("theme.config.hero.headline").GetProperty("zh-CN").GetString().Should().StartWith("[color=accent]");
        client.GetProperty("theme.config.hero.tags.0").GetProperty("zh-CN").GetString().Should().Be("One");
        client.GetProperty("theme.config.hero.tags.1").GetProperty("zh-CN").GetString().Should().BeEmpty();
        client.GetProperty("theme.config.hero.tags.1").GetProperty("en-US").GetString().Should().Be("Second");
        client.TryGetProperty("theme.config.brand.accent", out _).Should().BeFalse();
    }

    /// <summary>分类页应提供本页的分类翻译和分组后的作品链接，其他语言使用分类原名。</summary>
    [Fact]
    public async Task RenderAsync_LocalizesCategoryTitleAndFeaturedWorkLink()
    {
        await RenderIndexAsync(CreateThemeContext(includeEnglish: true), configureInput: async input =>
        {
            var names = new Dictionary<string, string> { ["en-US"] = "Tools" };
            await WriteEnvelopeAsync(input, "work-categories.json", new[] { new { name = "工具", localizedNames = names, slug = "tools", siteRelativeUrl = "/works/categories/tools/" } });
            var links = new[] { new { label = "Source", url = "https://external.example/" } };
            var localization = new { groupId = "tool" };
            await WriteEnvelopeAsync(input, "works.json", new[]
            {
                new { title = "工具甲", language = "zh-CN", status = "published", categorySlug = "tools", siteRelativeUrl = "/works/a/", localization, links },
                new { title = "Tool A", language = "en-US", status = "published", categorySlug = "tools", siteRelativeUrl = "/en/works/a/", localization, links },
            });
        }, inspectOutput: output =>
        {
            var category = File.ReadAllText(Path.Combine(output, "works/categories/tools/index.html"));
            var html = System.Net.WebUtility.HtmlDecode(category);
            const string key = "content.category.works.tools";
            ReadClientI18nValues(category, key).GetProperty("en-US").GetString().Should().Be("Tools");
            ReadClientI18nValues(category, key).GetProperty("zh-TW").GetString().Should().Be("工具");
            html.Should().Contain("""data-bocchi-i18n="content.category.works.tools">工具</h1>""");
            html.Should().Contain("data-bocchi-content-variants=").And.Contain("../../../en/works/a/");
            html.Should().Contain("""class="featured-work__figure" data-bocchi-content-link href="../../a/""");
        });
    }

    /// <summary>内置主题搜索无结果时展示校正后的日文文案。</summary>
    [Fact]
    public async Task RenderAsync_UsesJapaneseSearchEmptyTextFromBundledManifest()
    {
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "Themes/bocchi-mono/theme.json")));
        var i18n = manifest.RootElement.GetProperty("i18n");
        var context = CreateThemeContext(themeI18nKeys: i18n.GetProperty("keys").EnumerateArray().Cast<object>().ToArray());
        var localization = (Dictionary<string, object?>)context["localization"]!;
        localization["primaryLanguage"] = "ja-JP";
        localization["enabledLanguages"] = new[] { new { code = "ja-JP", nativeName = "日本語", englishName = "Japanese" } };
        context["features"] = new { search = true };
        var html = await RenderIndexAsync(context);
        System.Net.WebUtility.HtmlDecode(html).Should().Contain("""data-bocchi-i18n="theme.bocchi-mono.searchNoResults">該当が見つかりません。</p>""");
    }

    /// <summary>作品封面与头像按显示宽度选择 WebP，缺少派生时仍能使用原始图片。</summary>
    [Fact]
    public async Task RenderAsync_RendersResponsiveCoversAndAvatarsAtNestedPaths()
    {
        var image = new
        {
            path = "/media/photo.png", alt = "A & B", width = 800, height = 600,
            variants = new[]
            {
                new { path = "/media/_derived/full.webp", format = "webp", width = 800, height = 600 },
                new { path = "/media/_derived/small.webp", format = "webp", width = 480, height = 360 },
            },
        };
        await RenderIndexAsync(CreateThemeContext(), configureInput: async input =>
        {
            await WriteEnvelopeAsync(input, "notes.json", new[]
            {
                new { title = "Photo note", media = new[] { image }, status = "published", siteRelativeUrl = "/notes/a/" },
            });
            await WriteEnvelopeAsync(input, "pages.json", new[]
            {
                new { title = "About", template = "about", cover = image, status = "published", siteRelativeUrl = "/about/" },
            });
            await WriteEnvelopeAsync(input, "posts.json", new[]
            {
                new { title = "Article", cover = image, status = "published", siteRelativeUrl = "/posts/article/" },
            });
            await WriteEnvelopeAsync(input, "works.json", new[]
            {
                new { title = "Photo", cover = image, status = "published", siteRelativeUrl = "/works/photo/" },
                new { title = "Second photo", cover = image, status = "published", siteRelativeUrl = "/works/second/" },
            });
            await WriteEnvelopeAsync(input, "friends.json", new object[]
            {
                new { name = "Avatar", avatar = image, status = "published", url = "https://example.com/" },
                new { name = "Original", avatar = new { path = "/media/icon.svg" }, status = "published", url = "https://other.example/" },
            });
        }, inspectOutput: output =>
        {
            foreach (var (page, prefix, sizes) in new[]
                     {
                         ("works", "../", "42vw"), ("works/photo", "../../", "960px"),
                         ("posts/article", "../../", "960px"), ("friends", "../", "42px"), ("about", "../", "160px"),
                         ("notes", "../", "720px"),
                     })
            {
                var html = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(output, page, "index.html")), @">\s+<", "><");
                html.Should().Contain($"<picture><source type=\"image/webp\" srcset=\"{prefix}media/_derived/small.webp 480w, {prefix}media/_derived/full.webp 800w\"");
                html.Should().Contain(sizes + "\"><img ").And.Contain("width=\"800\" height=\"600\"").And.Contain("alt=\"A &amp; B\"");
                html.Should().Contain("decoding=\"async\"></picture>");
            }
            foreach (var (file, prefix) in new[] { ("index.html", ""), ("works/index.html", "../") })
            {
                var cards = File.ReadAllText(Path.Combine(output, file));
                var cardStart = cards.IndexOf("class=\"proj-card__cover\"", StringComparison.Ordinal);
                cardStart.Should().BeGreaterThan(0);
                cards[cardStart..].Should().Contain($"srcset=\"{prefix}media/_derived/small.webp 480w, {prefix}media/_derived/full.webp 800w\"")
                    .And.Contain("sizes=\"(max-width: 760px) 100vw, 50vw\"")
                    .And.Contain("loading=\"lazy\" decoding=\"async\"");
            }
            var friends = File.ReadAllText(Path.Combine(output, "friends/index.html"));
            friends.Should().Contain("""<img class="friend-avatar" src="../media/icon.svg" alt="" loading="lazy" decoding="async">""");
        });
    }

    /// <summary>验证 Theme 模板可以通过公共 t filter 解析自己的私有 i18n key。</summary>
    [Fact]
    public async Task RenderAsync_ResolvesThemeTextThroughTFilter()
    {
        var manifest = CreateManifest("cozy", "Cozy", "2.3.4");
        var context = CreateThemeContext(
            themeId: manifest.Id,
            themeI18nKeys:
            [
                CreateThemeI18nKey("theme.cozy.cardLabel", ("zh-CN", "舒适卡片")),
            ]);

        var html = await RenderIndexAsync(
            context,
            manifest: manifest,
            configureTheme: themeRoot => File.WriteAllText(
                Path.Combine(themeRoot, "templates", "pages", "index.liquid"),
                "{{ \"theme.cozy.cardLabel\" | t }}"));

        System.Net.WebUtility.HtmlDecode(html).Should().Contain("舒适卡片");
    }

    /// <summary>验证客户端语言包只收集当前 manifest 声明的 Theme 私有 key，不注入具体内置 Theme key。</summary>
    [Fact]
    public async Task RenderAsync_IncludesManifestThemeKeysInClientTextJson()
    {
        var manifest = CreateManifest("cozy", "Cozy", "2.3.4");
        var context = CreateThemeContext(
            themeId: manifest.Id,
            themeI18nKeys:
            [
                CreateThemeI18nKey("theme.cozy.cardLabel", ("zh-CN", "舒适卡片")),
            ]);

        var html = await RenderIndexAsync(context, manifest: manifest);

        var clientText = ReadClientI18nText(html);
        clientText.GetProperty("theme.cozy.cardLabel")
            .GetProperty("zh-CN")
            .GetString()
            .Should().Be("舒适卡片");
        clientText.EnumerateObject()
            .Select(property => property.Name)
            .Should().NotContain(key => key.StartsWith("theme.bocchi-mono", StringComparison.Ordinal));
    }

    /// <summary>验证 Fluid Static build 总是写出共享 runtime，并为根页面和嵌套页面生成正确相对 URL。</summary>
    [Fact]
    public async Task RenderAsync_WritesSharedRuntimeAndRelativizesScriptUrl()
    {
        string? runtimeSource = null;
        var indexHtml = await RenderIndexAsync(
            CreateThemeContext(),
            inspectOutput: outputDirectory => runtimeSource = File.ReadAllText(
                Path.Combine(outputDirectory, "_bocchi", "fluid-static-v1.js")));
        var articleHtml = await RenderSinglePostArticleAsync(
            showUpdatedAt: true,
            updatedAt: "2026-05-28T00:30:00Z");

        runtimeSource.Should().Contain("bocchi:languagechange");
        indexHtml.Should().Contain("src=\"_bocchi/fluid-static-v1.js\"");
        articleHtml.Should().Contain("src=\"../../../_bocchi/fluid-static-v1.js\"");
    }

    /// <summary>验证默认 Theme 的 inline text 渲染只开放受控 color 语法，其余 Markdown / HTML 都保持普通文本语义。</summary>
    [Fact]
    public async Task RenderAsync_RendersInlineColorTextWithoutTrustingMarkdownOrHtml()
    {
        var context = CreateThemeContext(
            heroTitle: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["zh-CN"] = "Plain <b>tag</b> & [link](https://example.com) [color=accent]Accent[/color] [color=#123ABC]Hex[/color] [color=accent]open [color=#123]nested[/color] tail",
            },
            heroSubtitle: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["zh-CN"] = "普通 <em>x</em> [link](https://example.com) [color=red]红[/color] [color=javascript:alert(1)]bad[/color] [color=accent][/color] [/color]",
            });

        var html = await RenderIndexAsync(context);
        var visibleHtml = System.Net.WebUtility.HtmlDecode(html);

        html.Should().Contain("""Plain &lt;b&gt;tag&lt;/b&gt; &amp; [link](https://example.com)""");
        html.Should().Contain("""<span style="color:var(--accent)">Accent</span>""");
        html.Should().Contain("""<span style="color:#123ABC">Hex</span>""");
        html.Should().Contain("""<span style="color:var(--accent)">open <span style="color:#123">nested</span> tail</span></h1>""");
        visibleHtml.Should().Contain("""普通 <em>x</em> [link](https://example.com) [color=red]红[/color] [color=javascript:alert(1)]bad[/color] <span style="color:var(--accent)"></span> [/color]</p>""");
        html.Should().NotContain("""style="color:red""");
        html.Should().NotContain("""style="color:javascript""");
        html.Should().NotContain("<b>tag</b>");
        html.Should().NotContain("<em>x</em>");
        html.Should().NotContain("<a href=\"https://example.com");
    }

    /// <summary>验证默认 Theme 文案解析的覆盖、manifest 默认值、语言回退和缺失 key 回退行为。</summary>
    [Fact]
    public async Task RenderAsync_ResolvesThemeTextOverridesDefaultsAndFallbacks()
    {
        var context = CreateThemeContext(
            localizationText: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["menu.home"] = CreateLanguageText(("zh-CN", "自定义首页")),
                ["theme.bocchi-mono.colophonBuiltWith"] = CreateLanguageText(("zh-CN", "主题私有覆盖")),
            },
            themeI18nKeys:
            [
                CreateThemeI18nKey("theme.bocchi-mono.colophonBuiltWith", ("zh-CN", "Manifest 页脚"), ("en-US", "Manifest footer")),
                CreateThemeI18nKey("theme.bocchi-mono.homeSelectedWriting", ("zh-CN", "Manifest 精选写作"), ("en-US", "Manifest selected writing")),
                CreateThemeI18nKey("theme.bocchi-mono.homeSelectedWork", ("en-US", "Manifest selected work")),
            ]);

        var html = await RenderIndexAsync(context);
        var visibleHtml = System.Net.WebUtility.HtmlDecode(html);

        visibleHtml.Should().Contain("""data-bocchi-i18n="menu.home">自定义首页</span>""");
        visibleHtml.Should().Contain("""data-bocchi-i18n="theme.bocchi-mono.colophonBuiltWith">主题私有覆盖</span>""");
        visibleHtml.Should().Contain("""data-bocchi-i18n="theme.bocchi-mono.homeSelectedWriting">Manifest 精选写作</span>""");
        visibleHtml.Should().Contain("""data-bocchi-i18n="theme.bocchi-mono.homeSelectedWork">Manifest selected work</span>""");
        visibleHtml.Should().Contain("""data-bocchi-i18n="theme.bocchi-mono.emptyList">theme.bocchi-mono.emptyList</div>""");
        visibleHtml.Should().NotContain("Manifest 页脚");
        visibleHtml.Should().NotContain("Built with Bocchi.");
    }

    /// <summary>验证自定义导航 Common i18n key 会进入前台客户端语言包，浏览器切换语言时不会停留在首屏文案。</summary>
    [Fact]
    public async Task RenderAsync_IncludesNavigationI18nKeysInClientTextJson()
    {
        var context = CreateThemeContext(
            localizationText: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["menu.custom.about-551516ab"] = CreateLanguageText(("zh-CN", "关于"), ("en-US", "About")),
            },
            includeEnglish: true);

        var html = await RenderIndexAsync(context, CreateNavigationWithCustomI18nLabel());
        var visibleHtml = System.Net.WebUtility.HtmlDecode(html);

        visibleHtml.Should().Contain("""data-bocchi-i18n="menu.custom.about-551516ab">关于</a>""");
        var values = ReadClientI18nValues(html, "menu.custom.about-551516ab");
        values.GetProperty("zh-CN").GetString().Should().Be("关于");
        values.GetProperty("en-US").GetString().Should().Be("About");
    }

    /// <summary>验证文章详情时间控件按更新时间配置选择默认态，同时保留点击切换需要的另一组时间事实。</summary>
    [Fact]
    public async Task RenderAsync_RendersArticleTimePreferenceAndTogglePayload()
    {
        var updatedHtml = await RenderSinglePostArticleAsync(showUpdatedAt: true, updatedAt: "2026-05-28T00:30:00Z");
        var updatedText = System.Net.WebUtility.HtmlDecode(updatedHtml);

        updatedHtml.Should().Contain("data-bocchi-article-time");
        updatedHtml.Should().Contain("data-bocchi-time=");
        updatedHtml.Should().Contain("data-bocchi-i18n=\"content.time.updatedAt\"");
        updatedHtml.Should().Contain("&quot;canToggle&quot;:true");
        updatedHtml.Should().Contain("&quot;offsetLabel&quot;");
        updatedHtml.Should().Contain("data-bocchi-time-kind=\"updated\"");
        updatedHtml.Should().Contain("Asia/Shanghai");
        updatedHtml.Should().NotContain("ASIA/SHANGHAI");
        updatedText.Should().Contain("修改于");
        updatedText.Should().Contain("2026-05-28 08:30");
        updatedText.Should().Contain("UTC+8");
        ReadClientI18nValues(updatedHtml, "content.time.authorTimeZone")
            .GetProperty("zh-CN")
            .GetString()
            .Should()
            .Be("作者时区");

        var writtenHtml = await RenderSinglePostArticleAsync(showUpdatedAt: false, updatedAt: "2026-05-28T00:30:00Z");
        var writtenText = System.Net.WebUtility.HtmlDecode(writtenHtml);
        writtenHtml.Should().Contain("data-bocchi-i18n=\"content.time.writtenAt\"");
        writtenHtml.Should().Contain("&quot;updated&quot;:{");
        writtenText.Should().Contain("编写于");
        writtenText.Should().Contain("2026-05-27 08:00");

        var sameInstantHtml = await RenderSinglePostArticleAsync(showUpdatedAt: true, updatedAt: "2026-05-27T08:00:00+08:00");
        var sameInstantText = System.Net.WebUtility.HtmlDecode(sameInstantHtml);
        sameInstantHtml.Should().Contain("&quot;canToggle&quot;:false");
        sameInstantText.Should().Contain("编写于");

        var missingUpdatedHtml = await RenderSinglePostArticleAsync(showUpdatedAt: true, updatedAt: null);
        var missingUpdatedText = System.Net.WebUtility.HtmlDecode(missingUpdatedHtml);
        missingUpdatedHtml.Should().Contain("&quot;canToggle&quot;:false");
        missingUpdatedText.Should().Contain("编写于");
        missingUpdatedHtml.Should().NotContain("&quot;updated&quot;:{");

        var ianaHtml = await RenderSinglePostArticleAsync(
            showUpdatedAt: true,
            updatedAt: "2026-05-28T00:30:00Z",
            timeZoneDisplayStyle: "ianaTimeZone");
        var ianaText = System.Net.WebUtility.HtmlDecode(ianaHtml);
        ianaHtml.Should().Contain("&quot;offsetLabel&quot;");
        ianaHtml.Should().Contain("data-bocchi-time-zone=\"ianaTimeZone\"");
        ianaText.Should().Contain("data-bocchi-time-offset>Asia/Shanghai</span>");
        ianaHtml.Should().NotContain("ASIA/SHANGHAI");
        ianaText.Should().Contain("Asia/Shanghai");
    }

    /// <summary>验证 renderer 只消费 Theme input 给出的 URL/SEO/语言事实，并在写出阶段完成相对化和资产复制。</summary>
    [Fact]
    public async Task RenderAsync_ConsumesThemeInputFactsForUrlsSeoLanguageAndAssets()
    {
        var root = Path.Combine(Path.GetTempPath(), "bocchi-fluid-static-" + Guid.NewGuid().ToString("N"));
        try
        {
            var themeRoot = Path.Combine(root, "theme");
            var inputDirectory = Path.Combine(root, "input");
            var outputDirectory = Path.Combine(root, "output");
            Directory.CreateDirectory(Path.Combine(themeRoot, "assets"));
            Directory.CreateDirectory(inputDirectory);
            CopyDefaultThemeFiles(themeRoot);
            await File.WriteAllTextAsync(Path.Combine(themeRoot, "assets", "app.css"), "/* renderer custom css */");

            var postAlternates = CreateAlternates(
                ("posts/2025/direct@zh-CN", "zh-CN", "Direct Post", "/posts/2025/direct/", "https://renderer.example/posts/2025/direct/"),
                ("posts/2025/direct@zh-TW", "zh-TW", "繁中文章", "/zh-TW/posts/2025/direct/", "https://renderer.example/zh-TW/posts/2025/direct/"));
            var pageAlternates = CreateAlternates(
                ("pages/about@zh-CN", "zh-CN", "About", "/about/", "https://renderer.example/about/"),
                ("pages/about@en-US", "en-US", "About English", "/en-US/about/", "https://renderer.example/en-US/about/"));
            var workAlternates = CreateAlternates(
                ("works/2026/direct@zh-CN", "zh-CN", "Direct Work", "/works/2026/direct/", "https://renderer.example/works/2026/direct/"),
                ("works/2026/direct@zh-TW", "zh-TW", "繁中作品", "/zh-TW/works/2026/direct/", "https://renderer.example/zh-TW/works/2026/direct/"));

            await WriteEnvelopeAsync(inputDirectory, "theme-context.json", CreateThemeContext(includeEnglish: true));
            await WriteEnvelopeAsync(inputDirectory, "navigation.json", CreateNavigationWithEnglishAboutVariant());
            await WriteEnvelopeAsync(inputDirectory, "post-categories.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "posts.json", new[]
            {
                CreateContentVariant(
                    "posts/2025/direct@zh-CN",
                    "posts/2025/direct",
                    "zh-CN",
                    "Direct Post",
                    "/posts/2025/direct/",
                    "https://renderer.example/posts/2025/direct/",
                    "<p>Primary body.</p>",
                    postAlternates),
                CreateContentVariant(
                    "posts/2025/direct@zh-TW",
                    "posts/2025/direct",
                    "zh-TW",
                    "繁中文章",
                    "/zh-TW/posts/2025/direct/",
                    "https://renderer.example/zh-TW/posts/2025/direct/",
                    "<p>繁中正文 <a href=\"/about/\">About</a></p>",
                    postAlternates,
                    isTranslation: true,
                    sourceContentId: "posts/2025/direct@zh-CN",
                    sourceLanguage: "zh-CN",
                    updatedAt: "2026-05-28T00:30:00Z"),
            });
            await WriteEnvelopeAsync(inputDirectory, "pages.json", new[]
            {
                CreateContentVariant("pages/about@zh-CN", "pages/about", "zh-CN", "About", "/about/", "https://renderer.example/about/", "<p>About body.</p>", pageAlternates),
                CreateContentVariant("pages/about@en-US", "pages/about", "en-US", "About English", "/en-US/about/", "https://renderer.example/en-US/about/", "<p>English about body.</p>", pageAlternates, isTranslation: true, sourceContentId: "pages/about@zh-CN", sourceLanguage: "zh-CN"),
            });
            await WriteEnvelopeAsync(inputDirectory, "works.json", new[]
            {
                CreateContentVariant("works/2026/direct@zh-CN", "works/2026/direct", "zh-CN", "Direct Work", "/works/2026/direct/", "https://renderer.example/works/2026/direct/", "<p>Work body.</p>", workAlternates),
                CreateContentVariant("works/2026/direct@zh-TW", "works/2026/direct", "zh-TW", "繁中作品", "/zh-TW/works/2026/direct/", "https://renderer.example/zh-TW/works/2026/direct/", "<p>作品正文。</p>", workAlternates, isTranslation: true, sourceContentId: "works/2026/direct@zh-CN", sourceLanguage: "zh-CN"),
            });
            await WriteEnvelopeAsync(inputDirectory, "notes.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "friends.json", Array.Empty<object>());

            await FluidStaticRenderer.RenderAsync(
                new FluidStaticRenderRequest
                {
                    ThemeRoot = themeRoot,
                    InputDirectory = inputDirectory,
                    OutputDirectory = outputDirectory,
                    Manifest = CreateManifest(),
                    BaseUrl = "https://renderer.example/",
                    Environment = "production",
                });

            var indexHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "index.html"));
            indexHtml.Should().Contain("href=\"assets/app.css\"");
            indexHtml.Should().Contain("src=\"_bocchi/fluid-static-v1.js\"");
            indexHtml.Should().Contain("href=\"posts/\"");
            indexHtml.Should().NotContain("""href="/""");
            indexHtml.Should().NotContain("""src="/""");
            var indexText = System.Net.WebUtility.HtmlDecode(indexHtml);
            indexText.Should().Contain("Direct Post");
            indexText.Should().Contain("Direct Work");
            indexText.Should().Contain("Direct Work summary");
            indexHtml.Should().Contain("""<h3><a href="works/2026/direct/" aria-label="Direct Work" data-bocchi-content-link><span data-bocchi-content-title>Direct Work</span></a></h3>""");
            indexHtml.Should().NotContain("proj-card__link");
            indexHtml.Should().Contain("data-bocchi-content-link");
            indexHtml.Should().Contain("data-bocchi-content-variants=");
            indexHtml.Should().Contain("zh-TW/posts/2025/direct/");
            indexHtml.Should().Contain("zh-TW/works/2026/direct/");
            indexText.Should().Contain("data-bocchi-nav-hrefs=");

            var postListHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "posts", "index.html"));
            var postListText = System.Net.WebUtility.HtmlDecode(postListHtml);
            postListText.Should().Contain("Direct Post");
            postListHtml.Should().Contain("zh-TW/posts/2025/direct/");
            CountOccurrences(postListHtml, "data-bocchi-content-variants=").Should().Be(1);
            var workListHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "works", "index.html"));
            var workListText = System.Net.WebUtility.HtmlDecode(workListHtml);
            workListText.Should().Contain("Direct Work");
            workListHtml.Should().Contain("zh-TW/works/2026/direct/");

            var postHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "zh-TW", "posts", "2025", "direct", "index.html"));
            postHtml.Should().Contain("""<html lang="zh-TW">""");
            postHtml.Should().Contain("""<link rel="canonical" href="https://renderer.example/zh-TW/posts/2025/direct/">""");
            postHtml.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://renderer.example/posts/2025/direct/">""");
            postHtml.Should().Contain("""<link rel="alternate" hreflang="zh-TW" href="https://renderer.example/zh-TW/posts/2025/direct/">""");
            postHtml.Should().Contain("""data-bocchi-article-time""");
            postHtml.Should().Contain("""data-bocchi-page-hrefs=""");
            postHtml.Should().NotContain("""data-bocchi-language-switch""");
            postHtml.Should().Contain("""data-bocchi-translation-notice""");
            postHtml.Should().Contain("data-bocchi-i18n=\"content.viewOriginal\"");
            postHtml.Should().Contain("data-bocchi-language-link=\"zh-CN\"");
            postHtml.Should().Contain("href=\"../../../../posts/2025/direct/\"");
            postHtml.Should().Contain("href=\"../../../../about/\"");
            postHtml.Should().Contain("href=\"../../../../assets/app.css\"");
            System.Net.WebUtility.HtmlDecode(postHtml).Should().NotContain("繁中文章 summary");
            postHtml.Should().NotContain("""href="/""");
            postHtml.Should().NotContain("""src="/""");

            var primaryPageHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "about", "index.html"));
            primaryPageHtml.Should().Contain("""data-bocchi-page-hrefs=""");
            primaryPageHtml.Should().Contain("""&quot;en-US&quot;:&quot;../en-US/about/&quot;""");
            primaryPageHtml.Should().Contain("""data-bocchi-nav-hrefs=""");
            primaryPageHtml.Should().Contain("""&quot;en-US&quot;:&quot;../en-US/about/&quot;""");

            var pageHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "en-US", "about", "index.html"));
            pageHtml.Should().Contain("""<html lang="en-US">""");
            pageHtml.Should().Contain("""<link rel="canonical" href="https://renderer.example/en-US/about/">""");
            pageHtml.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://renderer.example/about/">""");
            pageHtml.Should().Contain("""data-bocchi-page-hrefs=""");
            pageHtml.Should().Contain("""&quot;zh-CN&quot;:&quot;../../about/&quot;""");
            pageHtml.Should().Contain("""&quot;en-US&quot;:&quot;./&quot;""");
            pageHtml.Should().Contain("href=\"./\" class=\"active\" aria-current=\"page\" data-bocchi-i18n=\"menu.custom.about-551516ab\"");
            pageHtml.Should().NotContain("""data-bocchi-language-switch""");
            pageHtml.Should().Contain("""data-bocchi-translation-notice""");
            pageHtml.Should().Contain("data-bocchi-language-link=\"zh-CN\"");
            System.Net.WebUtility.HtmlDecode(pageHtml).Should().NotContain("About English summary");

            var workHtml = await File.ReadAllTextAsync(Path.Combine(outputDirectory, "zh-TW", "works", "2026", "direct", "index.html"));
            workHtml.Should().Contain("""<html lang="zh-TW">""");
            workHtml.Should().Contain("""<link rel="canonical" href="https://renderer.example/zh-TW/works/2026/direct/">""");
            workHtml.Should().Contain("""<link rel="alternate" hreflang="zh-CN" href="https://renderer.example/works/2026/direct/">""");
            workHtml.Should().Contain("""data-bocchi-page-hrefs=""");
            workHtml.Should().NotContain("""data-bocchi-language-switch""");
            workHtml.Should().Contain("""data-bocchi-translation-notice""");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>写入测试用 Theme Contract envelope，保持与 Generator 输出的外层结构一致。</summary>
    private static Task WriteEnvelopeAsync(string inputDirectory, string fileName, object data)
    {
        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["$schema"] = $"https://bocchi.local/schema/v1/{fileName}",
            ["contractVersion"] = ThemeContractVersion.Current,
            ["generatedAt"] = "2026-05-27T00:00:00Z",
            ["data"] = data,
        };
        return File.WriteAllTextAsync(Path.Combine(inputDirectory, fileName), JsonSerializer.Serialize(envelope, JsonOptions));
    }

    /// <summary>从页面内嵌客户端 i18n JSON 读取指定 key 的语言表，避免测试依赖 Unicode 转义形态。</summary>
    private static JsonElement ReadClientI18nValues(string html, string key)
        => ReadClientI18nText(html).GetProperty(key).Clone();

    /// <summary>读取页面内嵌客户端 i18n JSON 的完整 text 对象。</summary>
    private static JsonElement ReadClientI18nText(string html)
    {
        const string marker = """id="bocchi-i18n-data">""";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        start += marker.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        using var document = JsonDocument.Parse(html[start..end]);
        return document.RootElement.GetProperty("text").Clone();
    }

    /// <summary>创建 renderer 请求需要的最小 manifest；当前 renderer 不从这里派生 URL 或 SEO 信息。</summary>
    private static ThemeManifest CreateManifest(
        string id = "bocchi-mono",
        string name = "Bocchi Mono",
        string version = "0.1.0")
        => new()
        {
            Id = id,
            Name = name,
            Version = version,
            ContractVersion = ThemeContractVersion.Current,
        };

    /// <summary>创建默认 Theme 渲染所需的最小 theme-context 数据。</summary>
    private static Dictionary<string, object?> CreateThemeContext(
        IReadOnlyDictionary<string, object?>? localizationText = null,
        IReadOnlyList<object>? themeI18nKeys = null,
        IReadOnlyDictionary<string, string>? heroTitle = null,
        IReadOnlyDictionary<string, string>? heroSubtitle = null,
        bool includeEnglish = false,
        bool showUpdatedAt = true,
        string timeZoneDisplayStyle = "utcOffset",
        string themeId = "bocchi-mono",
        IReadOnlyDictionary<string, object?>? themeConfig = null)
        => new(StringComparer.Ordinal)
        {
            ["site"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["title"] = "Renderer Site",
                ["defaultTitle"] = "Renderer Site",
                ["description"] = "Renderer focused test site",
                ["language"] = "zh-CN",
                ["baseUrl"] = "https://renderer.example/",
                ["copyrightNotice"] = "Copyright 2026 Renderer Site.",
                ["timeZone"] = "Asia/Shanghai",
            },
            ["author"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["displayName"] = "Renderer Author",
                ["timeZone"] = "Asia/Shanghai",
            },
            ["build"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["mode"] = "full",
                ["generatedAt"] = "2026-05-27T00:00:00Z",
                ["includeDrafts"] = false,
            },
            ["theme"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = themeId,
                ["config"] = themeConfig ?? new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["visual"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["accentColor"] = "#E85D3A",
                    },
                    ["reading"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["showUpdatedAt"] = showUpdatedAt,
                        ["timeZoneDisplayStyle"] = timeZoneDisplayStyle,
                    },
                    ["home"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["featuredPosts"] = 2,
                        ["featuredWorks"] = 2,
                        ["recentNotes"] = 2,
                        ["heroTitle"] = heroTitle ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["zh-CN"] = "Renderer Home",
                        },
                        ["heroSubtitle"] = heroSubtitle ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["zh-CN"] = "Renderer Subtitle",
                        },
                        ["tags"] = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["zh-CN"] = ["Renderer"],
                        },
                    },
                },
                ["i18n"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["defaultLanguage"] = "en-US",
                    ["keys"] = themeI18nKeys ?? Array.Empty<object>(),
                },
            },
            ["localization"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["primaryLanguage"] = "zh-CN",
                ["urlPolicy"] = "PrimaryUnprefixed",
                ["enabledLanguages"] = CreateEnabledLanguages(includeEnglish),
                ["text"] = localizationText ?? new Dictionary<string, object?>(StringComparer.Ordinal),
            },
        };

    /// <summary>创建测试语言列表；需要覆盖浏览器切换英文时才加入 en-US。</summary>
    private static Dictionary<string, object?>[] CreateEnabledLanguages(bool includeEnglish)
    {
        var languages = new List<Dictionary<string, object?>>
        {
            new(StringComparer.Ordinal)
            {
                ["code"] = "zh-CN",
                ["nativeName"] = "简体中文",
                ["englishName"] = "Simplified Chinese",
            },
        };
        if (includeEnglish)
        {
            languages.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = "en-US",
                ["nativeName"] = "English",
                ["englishName"] = "English",
            });
        }

        languages.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = "zh-TW",
            ["nativeName"] = "繁體中文",
            ["englishName"] = "Traditional Chinese",
        });
        return languages.ToArray();
    }

    /// <summary>执行一次最小首页渲染，方便 focused tests 验证默认 Theme 文案模型。</summary>
    private static async Task<string> RenderIndexAsync(
        Dictionary<string, object?> themeContext,
        object? navigation = null,
        Action<string>? configureTheme = null,
        ThemeManifest? manifest = null,
        Action<string>? inspectOutput = null,
        bool useDefaultTheme = true,
        Func<string, Task>? configureInput = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "bocchi-fluid-static-" + Guid.NewGuid().ToString("N"));
        try
        {
            var themeRoot = Path.Combine(root, "theme");
            var inputDirectory = Path.Combine(root, "input");
            var outputDirectory = Path.Combine(root, "output");
            Directory.CreateDirectory(themeRoot);
            Directory.CreateDirectory(inputDirectory);
            if (useDefaultTheme) CopyDefaultThemeFiles(themeRoot);
            configureTheme?.Invoke(themeRoot);

            await WriteMinimalInputAsync(inputDirectory, themeContext, navigation ?? CreateNavigation());
            if (configureInput is not null) await configureInput(inputDirectory);
            await FluidStaticRenderer.RenderAsync(
                new FluidStaticRenderRequest
                {
                    ThemeRoot = themeRoot,
                    InputDirectory = inputDirectory,
                    OutputDirectory = outputDirectory,
                    Manifest = manifest ?? CreateManifest(),
                    BaseUrl = "https://renderer.example/",
                    Environment = "production",
                });

            inspectOutput?.Invoke(outputDirectory);
            return await File.ReadAllTextAsync(Path.Combine(outputDirectory, "index.html"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>渲染单篇文章详情页，专门保护文章 caption 中的交互式时间控件。</summary>
    private static async Task<string> RenderSinglePostArticleAsync(
        bool showUpdatedAt,
        string? updatedAt,
        string timeZoneDisplayStyle = "utcOffset")
    {
        var root = Path.Combine(Path.GetTempPath(), "bocchi-fluid-static-" + Guid.NewGuid().ToString("N"));
        try
        {
            var themeRoot = Path.Combine(root, "theme");
            var inputDirectory = Path.Combine(root, "input");
            var outputDirectory = Path.Combine(root, "output");
            Directory.CreateDirectory(themeRoot);
            Directory.CreateDirectory(inputDirectory);
            CopyDefaultThemeFiles(themeRoot);

            var alternates = new[]
            {
                CreateAlternate(("posts/2026/time@zh-CN", "zh-CN", "时间文章", "/posts/2026/time/", "https://renderer.example/posts/2026/time/")),
            };
            await WriteEnvelopeAsync(
                inputDirectory,
                "theme-context.json",
                CreateThemeContext(showUpdatedAt: showUpdatedAt, timeZoneDisplayStyle: timeZoneDisplayStyle));
            await WriteEnvelopeAsync(inputDirectory, "navigation.json", CreateNavigation());
            await WriteEnvelopeAsync(inputDirectory, "post-categories.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "posts.json", new[]
            {
                CreateContentVariant(
                    "posts/2026/time@zh-CN",
                    "posts/2026/time",
                    "zh-CN",
                    "时间文章",
                    "/posts/2026/time/",
                    "https://renderer.example/posts/2026/time/",
                    "<p>正文。</p>",
                    alternates,
                    updatedAt: updatedAt),
            });
            await WriteEnvelopeAsync(inputDirectory, "pages.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "works.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "notes.json", Array.Empty<object>());
            await WriteEnvelopeAsync(inputDirectory, "friends.json", Array.Empty<object>());

            await FluidStaticRenderer.RenderAsync(
                new FluidStaticRenderRequest
                {
                    ThemeRoot = themeRoot,
                    InputDirectory = inputDirectory,
                    OutputDirectory = outputDirectory,
                    Manifest = CreateManifest(),
                    BaseUrl = "https://renderer.example/",
                    Environment = "production",
                });

            return await File.ReadAllTextAsync(Path.Combine(outputDirectory, "posts", "2026", "time", "index.html"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>写入渲染首页所需的最小 Theme Contract 输入集合。</summary>
    private static async Task WriteMinimalInputAsync(string inputDirectory, Dictionary<string, object?> themeContext, object navigation)
    {
        await WriteEnvelopeAsync(inputDirectory, "theme-context.json", themeContext);
        await WriteEnvelopeAsync(inputDirectory, "navigation.json", navigation);
        await WriteEnvelopeAsync(inputDirectory, "post-categories.json", Array.Empty<object>());
        await WriteEnvelopeAsync(inputDirectory, "posts.json", Array.Empty<object>());
        await WriteEnvelopeAsync(inputDirectory, "pages.json", Array.Empty<object>());
        await WriteEnvelopeAsync(inputDirectory, "works.json", Array.Empty<object>());
        await WriteEnvelopeAsync(inputDirectory, "notes.json", Array.Empty<object>());
        await WriteEnvelopeAsync(inputDirectory, "friends.json", Array.Empty<object>());
    }

    /// <summary>把仓库中的具体默认 Theme 模板和 schema 显式复制到测试 Theme Root，避免测试依赖 renderer 的跨 Theme fallback。</summary>
    private static void CopyDefaultThemeFiles(string themeRoot)
    {
        var repositoryRoot = FindRepositoryRoot();
        var sourceRoot = Path.Combine(repositoryRoot, "Themes", "bocchi-mono");
        CopyDirectory(Path.Combine(sourceRoot, "templates"), Path.Combine(themeRoot, "templates"));
        File.Copy(Path.Combine(sourceRoot, "config-schema.json"), Path.Combine(themeRoot, "config-schema.json"), overwrite: true);
    }

    /// <summary>从测试程序集目录向上定位 solution 根，避免依赖 dotnet test 的当前工作目录。</summary>
    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bocchi.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("无法定位 Bocchi solution 根目录。");
    }

    /// <summary>递归复制测试需要的 Theme 源目录，并保留相对结构。</summary>
    private static void CopyDirectory(string source, string destination)
    {
        foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(source, sourceFile);
            var destinationFile = Path.Combine(destination, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
    }

    /// <summary>创建一个 Theme manifest i18n key 默认值声明。</summary>
    private static Dictionary<string, object?> CreateThemeI18nKey(
        string key,
        params (string Language, string Value)[] values)
        => new(StringComparer.Ordinal)
        {
            ["key"] = key,
            ["title"] = key,
            ["defaultValues"] = CreateLanguageText(values),
        };

    /// <summary>创建 language -> text 的测试用 plain text 文案对象。</summary>
    private static Dictionary<string, string> CreateLanguageText(params (string Language, string Value)[] values)
        => values.ToDictionary(value => value.Language, value => value.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>创建测试导航，供相对 URL 改写覆盖首页与列表链接。</summary>
    private static Dictionary<string, object?> CreateNavigation()
        => new(StringComparer.Ordinal)
        {
            ["items"] = new[]
            {
                CreateNavigationItem("home", "Home", "/"),
                CreateNavigationItem("posts", "Posts", "/posts/"),
                CreateNavigationItem(
                    "about",
                    "About",
                    "/about/",
                    languageHrefs: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-CN"] = "/about/",
                        ["zh-TW"] = "/zh-TW/about/",
                    }),
            },
        };

    /// <summary>创建 About 拥有 en-US variant 的导航，覆盖前台语言上下文切换真实用户场景。</summary>
    private static Dictionary<string, object?> CreateNavigationWithEnglishAboutVariant()
        => new(StringComparer.Ordinal)
        {
            ["items"] = new[]
            {
                CreateNavigationItem("home", "Home", "/"),
                CreateNavigationItem("posts", "Posts", "/posts/"),
                CreateNavigationItem(
                    "about",
                    "About",
                    "/about/",
                    "menu.custom.about-551516ab",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-CN"] = "/about/",
                        ["en-US"] = "/en-US/about/",
                    }),
            },
        };

    /// <summary>创建带自定义 Common i18n 文案的测试导航，模拟 Dashboard 生成的 menu.custom.* key。</summary>
    private static Dictionary<string, object?> CreateNavigationWithCustomI18nLabel()
        => new(StringComparer.Ordinal)
        {
            ["items"] = new[]
            {
                CreateNavigationItem("about", "关于", "/about/", "menu.custom.about-551516ab"),
            },
        };

    /// <summary>创建单个导航节点。</summary>
    private static Dictionary<string, object?> CreateNavigationItem(
        string id,
        string label,
        string href,
        string? commonI18nKey = null,
        IReadOnlyDictionary<string, string>? languageHrefs = null)
        => new(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["label"] = label,
            ["href"] = href,
            ["languageHrefs"] = languageHrefs,
            ["labelI18n"] = string.IsNullOrWhiteSpace(commonI18nKey)
                ? null
                : new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["scope"] = "common",
                    ["key"] = commonI18nKey,
                    ["raw"] = "i18n://common@" + commonI18nKey,
                },
            ["children"] = Array.Empty<object>(),
        };

    /// <summary>统计静态 HTML 片段出现次数，避免 data attribute 中的备用语言标题干扰可见列表断言。</summary>
    private static int CountOccurrences(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>创建一组主语言与翻译 variant 的 alternate 事实。</summary>
    private static Dictionary<string, object?>[] CreateAlternates(
        (string ContentId, string Language, string Title, string SiteRelativeUrl, string Href) primary,
        (string ContentId, string Language, string Title, string SiteRelativeUrl, string Href) translation)
        => [CreateAlternate(primary), CreateAlternate(translation)];

    /// <summary>创建单个 alternate 事实，模拟 T06 已输出的稳定 URL 字段。</summary>
    private static Dictionary<string, object?> CreateAlternate(
        (string ContentId, string Language, string Title, string SiteRelativeUrl, string Href) alternate)
        => new(StringComparer.Ordinal)
        {
            ["contentId"] = alternate.ContentId,
            ["language"] = alternate.Language,
            ["title"] = alternate.Title,
            ["siteRelativeUrl"] = alternate.SiteRelativeUrl,
            ["href"] = alternate.Href,
            ["hreflang"] = alternate.Language,
        };

    /// <summary>创建 Post/Page/Work 共用的内容 variant 输入。</summary>
    private static Dictionary<string, object?> CreateContentVariant(
        string id,
        string groupId,
        string language,
        string title,
        string siteRelativeUrl,
        string canonicalUrl,
        string html,
        Dictionary<string, object?>[] alternates,
        bool isTranslation = false,
        string sourceContentId = "",
        string sourceLanguage = "",
        string publishedAt = "2026-05-27T00:00:00Z",
        string? updatedAt = null)
        => new(StringComparer.Ordinal)
        {
            ["id"] = id,
            ["title"] = title,
            ["summary"] = title + " summary",
            ["slug"] = siteRelativeUrl.Trim('/').Split('/').Last(),
            ["status"] = "published",
            ["language"] = language,
            ["siteRelativeUrl"] = siteRelativeUrl,
            ["canonicalUrl"] = canonicalUrl,
            ["publishedAt"] = publishedAt,
            ["updatedAt"] = updatedAt,
            ["html"] = html,
            ["tags"] = Array.Empty<string>(),
            ["stack"] = Array.Empty<string>(),
            ["links"] = Array.Empty<object>(),
            ["localization"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["groupId"] = groupId,
                ["isTranslation"] = isTranslation,
                ["sourceContentId"] = sourceContentId,
                ["sourceLanguage"] = sourceLanguage,
                ["alternates"] = alternates,
            },
        };
}
