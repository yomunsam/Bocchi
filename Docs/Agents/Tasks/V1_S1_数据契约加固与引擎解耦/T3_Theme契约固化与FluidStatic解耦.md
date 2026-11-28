# T3：Theme 契约固化与 FluidStatic 解耦

- **所属 Step**：`V1_S1_数据契约加固与引擎解耦`
- **推荐执行者**：**Astra**（涉及 `bocchi-mono` 模板、主题开发指南与 Theme 定制 UI）
- **迁移所有权**：**无**（禁止修改 `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **并行约束**：严禁修改 `BuildOrchestrator.cs`、`HomeServerSetupService.cs`、`Src/Core/Bocchi.Workspace/**`、`Src/Core/Bocchi.ContentModel/**`、`Src/Core/Bocchi.Generator/ContentGraph/**`、`Src/Core/Bocchi.Generator/SiteArtifacts/**`、`Src/Core/Bocchi.Generator/ThemeInputs/**`、`AGENTS.md`。

---

## 一、任务目标

按已拍板的 **方案 A** 彻底冻结干净、可扩展的 Theme Contract v1 与公共 `fluid-static` 引擎：
1. 从 `Bocchi.Theme.FluidStatic` 中彻底移除全部 `bocchi-mono` 私有键名与耦合逻辑，换成通用的 schema 驱动机制与通用安全 Liquid Filters；
2. 同步把 `Themes/bocchi-mono/` 迁移到新通用契约并升版至 `0.4.0`（含修正日文拼写错误），同步更新 `Docs/Guide_Hans/Themes/0_开发Theme的方式.md`；
3. 为 `config-schema.json` 补齐 `schemaVersion` 校验与 `visibleWhen` 条件显隐；
4. 修复内置 Theme 升级时无法清理已删除/重命名旧文件的问题；
5. 建立 `state/theme-config/{themeId}.json` 与 SQLite 的单源启动同步机制。

---

## 二、详细需求

### 2.1 `FluidStaticRenderer` 彻底剥离 `bocchi-mono` 硬编码（`Src/Themes/Bocchi.Theme.FluidStatic/`）

逐项审查并重塑公共引擎：
1. **剥离私有硬编码（`FluidStaticRenderer.Model.cs`、`FluidStaticRenderer.cs`、`FluidStaticRenderer.ContentMapping.cs`）**：
   - 删除 `HomeHeroTitleClientKey`、`HomeHeroSubtitleClientKey`、`HomeTagClientKeyPrefix`、`CreateHomeCopyModel` 等绑死 `home.heroTitle`/`home.heroSubtitle`/`home.tags` 的代码；
   - `CreateTextModel` 清理所有 `ThemeTextKey(theme, ...)` 私有键（`homeSelectedWriting`、`homeSelectedWork`、`homeRecentNotes`、`all`、`emptyList`、`colophonBuiltWith`、`searchLabel`、`searchPlaceholder`、`searchNoResults`、`linkLabel`、`pageLabel`、`articleBackPrefix`、`toggleAppearance`、`languageSwitchLabel`、`currentLanguageLabel`），`text` 字典仅保留真正的 Common 通用键（`common.*`、`menu.*`、`content.*`）；Theme 私有文案一律由模板直接调用 `{{ 'theme.<id>.<key>' | t }}`（或直接从 `localization.textJson` 客户端切换）；
   - `SiteInfo` / `CreateSiteModel` 删除 `AccentColor`、`CjkFontStylesheetUrl`、`CjkFontOrigin`（这些是 `bocchi-mono` 的 `config-schema.json` 私有配置，不应挂在 `site` 对象上）；`theme.config` 已经向模板暴露完整配置，模板应从 `theme.config` 读取并通过通用 filter 做安全校验；
   - `FluidStaticRenderer.cs` 首页模型不再硬编码读取 `home.featuredPosts`/`home.featuredWorks`/`home.recentNotes` 并预先截断；改为向 `index.liquid` 暴露完整的 `posts`、`works`、`notes`、`friends`、`postCategories`、`workCategories`（保留 `hasPosts`/`hasWorks`/`hasNotes` 等通用布尔辅助），由主题模板自己决定 `limit`（Liquid 原生 `limit` filter）与展示；
   - `FluidStaticRenderer.ContentMapping.cs` 详情页与时间模型不再在引擎里写死读取 `reading.showUpdatedAt` 或 `reading.timeZoneDisplayStyle`，而是同时向模板暴露通用的时间字段（如 `publishedAtIso`、`displayDateTime`、`updatedAtIso`、`displayUpdatedAt`、`hasUpdatedAt`、`utcOffsetLabel`、`authorTimeZone`），由模板自己读取 `theme.config` 决定展示方式！
   - `FluidStaticRenderer.Input.cs` & `FluidStaticRenderer.cs`：可选读取 `work-categories.json`（**文件不存在时视为空数组，不得报错**，保证在 T2 尚未合流前 `FluidStaticRenderer` 可独立编译运行）；当 `work-categories.json` 非空时，渲染 `/works/categories/{slug}/index.html`（复用 `works` 模板，行为与 `post-categories.json` 对称）。

2. **通用 Schema 驱动的客户端多语言配置（零硬编码）**：
   - 读取当前 Theme 的 `config-schema.json`，自动遍历所有 group 下的 field：
     - 对所有 `type == "localizedText"` 的字段（无论 key 叫什么，如 `hero.headline` 或 `home.heroTitle`），读取 `theme.config.<dottedKey>`（已由 `WriteThemeInputStage` 合并默认值后的多语言字典），自动生成客户端虚拟 i18n key `theme.config.<dottedKey>` 并注入 `localization.textJson`（供 `fluid-static-v1.js` 的 `data-bocchi-i18n` 在浏览器端切换语言）；
     - 对所有 `type == "localizedTextList"` 的字段，按语言长度最大值生成槽位虚拟 key `theme.config.<dottedKey>.<index>` 并注入 `localization.textJson`；
   - 注意确保 `bocchi-i18n-data` 只包含当前主题声明或页面用到的 keys，避免泄露未声明敏感数据。

3. **通用安全 Liquid Filters（`FluidStaticLiquidRenderer.cs`）**：
   在保留既有 `html` 与 `t` 之外，新增以下 4 个通用 Filter（注意对入参空值与类型做健壮防御）：
   - `localize`：
     - 输入为多语言字典（`IDictionary` / `Dictionary<string, object?>`）或字符串时：按当前模板上下文语言 `currentLanguage → primaryLanguage → enabledLanguages → first` 解析并返回对应字符串；
     - 若字典内的值是列表（`localizedTextList` 场景），则解析返回当前语言的字符串数组（可直接给 `{% for tag in ... %}` 使用）！
   - `inline_color`：
     - 借助 `FluidStaticInlineTextRenderer.Render(..., "inlineColor")` 把受控 `[color=#RRGGBB]...[/color]` 或 `[color=accent]...[/color]` 渲染为受控 `<span style="color:...">...</span>`，**其他所有 HTML 字符一律先做 HTML 转义防止 XSS**，返回值标记 `encode: false`。
   - `safe_css_color`：
     - 校验输入是否为合法 `#RGB` 或 `#RRGGBB` Hex 颜色（不允许分号、括号、`url(` 或任意 CSS 注入），合法则返回原值，非法或空值则返回参数传入的 fallback（默认 `#E85D3A`）。
   - `url_origin`：
     - 仅当输入为合法 `https://` 绝对 URL（不含空白/控制字符且 `Host` 非空）时返回 `https://host[:port]`，否则返回空字符串。

4. **同步迁移 `Themes/bocchi-mono/` 并升级至 `0.4.0`**：
   - 更新 `Themes/bocchi-mono/templates/layouts/base.liquid` 与 `pages/*.liquid`，全面改用上述通用模型与 Filters，例如：
     - `{{ 'theme.bocchi-mono.searchLabel' | t }}`、`{{ 'theme.bocchi-mono.colophonBuiltWith' | t }}` 等；
     - `{{ theme.config.visual.accentColor | safe_css_color: '#E85D3A' }}`；
     - `{% assign cjkUrl = theme.config.visual.cjkFontStylesheetUrl %}{% assign cjkOrigin = cjkUrl | url_origin %}`；
     - `{{ theme.config.home.heroTitle | localize | inline_color }}`、`{% assign homeTags = theme.config.home.tags | localize %}`；
     - `{% for item in posts limit: postLimit %}`（从 `theme.config.home.featuredPosts` 取数）；
     - `article.liquid` 根据 `theme.config.reading.showUpdatedAt` 与 `theme.config.reading.timeZoneDisplayStyle` 决定显示风格；
   - 保持 `bocchi-mono` 全部生成页面（首页、列表、详情、分类、友链、独立页、404、双时区 `bocchi-time`、语言切换、本地搜索）**HTML 结构与交互完全等价无回归**；
   - 修正 `Themes/bocchi-mono/theme.json` 第 290 行日文拼写错误：`該当つかりません。` → `該当が見つかりません。`；
   - 更新 `Themes/bocchi-mono/theme.json` `"version": "0.4.0"` 与 `Src/Themes/Bocchi.Themes.BuiltIn.Bundle/DefaultThemeBundle.cs` `ThemeVersion = "0.4.0"`；
   - 更新 `Docs/Guide_Hans/Themes/0_开发Theme的方式.md` 补充通用变量模型、`localize` / `inline_color` / `safe_css_color` / `url_origin` filters 与 `localizedText` 自动客户端切换说明。

### 2.2 `config-schema.json` 的 `schemaVersion` 校验与 `visibleWhen` 条件显隐

1. **`Src/Core/Bocchi.GeneratorContract/ThemeConfigSchema.cs`**：
   - `ThemeConfigSchema` 新增 `public string? SchemaVersion { get; init; }`；
   - `ThemeConfigField` 补齐 `Placeholder`、`HelpText`、`Required` 与 `VisibleWhen`（新增强类型结构化记录 `ThemeConfigVisibilityRule`：支持 `Key`、`Equals`（JSON `"equals"`）、`NotEquals`（JSON `"notEquals"`）、`In`、`All`、`Any`——对应 `Docs/Architecture.md §7.4`）；
   - 注意使用 `[JsonPropertyName("equals")]` / `[JsonPropertyName("notEquals")]` 等与 JSON 键名精确对齐，并用 `JsonElement?` 兼容布尔、字符串、数字等多种比较值。
2. **校验（`ThemePackageService.cs`、`ThemeResolver.cs`）**：
   - 解析 `config-schema.json` 时校验 `schemaVersion`：缺省/空白视为 `"1.0"`；必须是 `1.x`（可复用 `ThemeContractVersion.IsCompatible` 或等价 `1.x` 校验），非 `1.x` 产生阻塞性 `ThemeDiagnostic`（如 `theme-config-schema-version-unsupported`）；
   - 校验 `visibleWhen` 节点规则合法（叶子需有 `key` 且至少指定 `equals`/`notEquals`/`in`，组合节点需有 `all`/`any`，并限制最大递归深度例如 10 层防恶意深层嵌套）；合法但不满足类型要求时报错阻断安装/标记不可用。
3. **定制 UI 条件渲染（`ThemeSettingsService.Schema.cs`、`ThemeCustomizationView.cs`、`ThemeCustomization.razor*`）**：
   - `ThemeConfigFieldView` 携带 `VisibleWhen`；
   - 在 `ThemeCustomization.razor` 渲染字段列表前按当前内存表单状态实时求值 `IsFieldVisible(field)`；条件不满足时**隐藏该字段 UI**，但保存时**不破坏性删除该隐藏字段已有的配置值**（或按原逻辑安全保留）。UI 风格保持既有 `.bocchi-theme-field` 规范，不得破坏无 `visibleWhen` 字段的布局。

### 2.3 内置 Theme 升级清理已删/改名旧文件（`DefaultThemeBundle.cs`）

- 现状：`DefaultThemeBundle.EnsureAsync` 只遍历 `DefaultThemeBundleResources.Files`，不检查 `previous` 哈希清单里已从内置包移除的旧路径。
- 要求：
  - 在 `DefaultThemeBundle.EnsureAsync` 处理完当前包文件后，遍历 `previous` 中所有**不在当前 `DefaultThemeBundleResources.Files` 集合内**的旧相对路径 `oldRelPath`：
    - 计算磁盘路径 `oldDest`；若磁盘上已不存在，直接略过（不再记入 `next`）；
    - 若磁盘文件存在且当前 SHA-256 **等于** `previous[oldRelPath]`（说明用户从未改动过该旧内置文件）：删除 `oldDest` 并向上清理空目录（严格限制在 `themeRoot` 内部，绝不删 `themeRoot` 本身）；
    - 若磁盘文件存在且当前 SHA-256 **不等于** `previous[oldRelPath]`（用户改过）：**保留用户文件**，将其加入返回的 `edited` 列表，并在 `next[oldRelPath]` 保留 `previous[oldRelPath]` 以便下次启动继续提示。

### 2.4 Theme 配置单源对齐（`ThemeSettingsService.cs`）

- 现状：构建读 `state/theme-config/{themeId}.json`，后台只读数据库 `ThemeConfigurationRecords`，且启动时不对齐。
- 要求：
  - 在 `ThemeSettingsService` 中新增 `EnsureSyncedAsync(CancellationToken)`（将在合流阶段接入 `HomeServerSetupService.EnsureDatabaseAsync`）：
    - 扫描 `_layout.ThemeConfigDirectory` 下所有 `*.json`：若文件内容为合法 JSON object，且文件存在，以文件为准同步写入数据库 `ThemeConfigurationRecords.ConfigurationJson`（ThemeConfig JSON 以文件为权威，避免恢复备份或手动替换后后台界面显示旧值）；若文件损坏则记日志跳过不覆盖磁盘；
    - 遍历数据库中已有 `ThemeConfigurationRecords`（且 `ConfigurationJson` 非空、非 `"{}"`）：若磁盘缺少对应的 `{themeId}.json` 文件，则补写到磁盘；
    - 这样无论从完整备份恢复、迁移还是直接拷贝 `state/theme-config/`，DB 与文件始终保持一致。

---

## 三、文件边界与禁改区

- **允许修改**：
  - `Src/Core/Bocchi.GeneratorContract/ThemeConfigSchema.cs`
  - `Src/Core/Bocchi.Generator/Theme/ThemePackageService.cs`
  - `Src/Core/Bocchi.Generator/Theme/ThemeResolver.cs`
  - `Src/Themes/Bocchi.Theme.FluidStatic/**`
  - `Src/Themes/Bocchi.Themes.BuiltIn.Bundle/**`
  - `Themes/bocchi-mono/**`
  - `Src/HomeServer/Bocchi.HomeServer/Services/ThemeSettingsService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/ThemeSettingsService.Schema.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/ThemeCustomizationView.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Site/ThemeCustomization.razor*`
  - `Docs/Guide_Hans/Themes/0_开发Theme的方式.md`
  - `Tests/Bocchi.GeneratorContract.Tests/ThemeContractTests.cs`
  - `Tests/Bocchi.Generator.Tests/{FluidStaticRendererTests,DefaultThemeBundleUpgradeTests,ThemePackageServiceTests,ThemeResolverTests}.cs`
  - `Tests/Bocchi.HomeServer.Tests/{ThemeCustomizationComponentTests,ThemeCjkFontSettingTests}.cs`
- **严格禁止修改**：
  - `Src/HomeServer/Bocchi.HomeServer/Build/BuildOrchestrator.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/HomeServerSetupService.cs`
  - `Src/Core/Bocchi.ContentModel/**`、`Src/Core/Bocchi.Workspace/**`
  - `Src/Core/Bocchi.Generator/ContentGraph/**`、`Src/Core/Bocchi.Generator/SiteArtifacts/**`、`Src/Core/Bocchi.Generator/ThemeInputs/**`、`Src/Core/Bocchi.Generator/Pipeline/**`
  - `Src/HomeServer/Bocchi.HomeServer/Data/**`、`AGENTS.md`

---

## 四、测试要求（含真实负向断言）

1. **`FluidStaticRendererTests.cs`（第三方通用主题实测 + 安全负向测试）**：
   - **纯第三方 Theme 测试**：在临时目录创建一个**完全不包含任何 `bocchi-mono` 键名**的 `fluid-static` 主题（`id = "custom-demo"`，自定义 `brand.accent`、`hero.headline`（`localizedText` + `inlineColor`）、`hero.tags`（`localizedTextList`）、私有 `theme.custom-demo.*` key），跑完整 `FluidStaticRenderer.RenderAsync`，断言渲染成功、`bocchi-i18n-data` 自动包含 `theme.config.hero.headline` 与 `theme.config.hero.tags.0`；
   - **安全负向断言**：`safe_css_color` 拦截 `"red; background:url(evil)"` 并回退；`url_origin` 拦截 `"javascript:alert(1)"` 和 `"http://insecure.example/f.css"` 返回空；`inline_color` 对 `<script>alert(1)</script>` 进行 HTML 转义；
   - **`bocchi-mono` 回归**：全部既有 `bocchi-mono` 渲染测试通过，且日文 `"該当が見つかりません。"` 拼写正确。
2. **`ThemeContractTests.cs` / `ThemePackageServiceTests.cs` / `ThemeResolverTests.cs`**：
   - `config-schema.json` 带 `"schemaVersion": "2.0"` 被拒绝；带合法 `"schemaVersion": "1.0"` 和复杂 `visibleWhen`（`equals` / `notEquals` / `in` / `all` / `any`）通过；非法 `visibleWhen`（缺 `key` 或超深嵌套）被拒绝。
3. **`ThemeCustomizationComponentTests.cs`**：
   - 测试带 `visibleWhen` 的 schema 在 Blazor 组件中的动态显隐交互（切换开关字段值时，依赖字段即时显示/隐藏，且隐藏后保存不丢已有配置）；
   - 验证 UI 文本仍走 i18n，无硬编码文案或粗体滥用。
4. **`DefaultThemeBundleUpgradeTests.cs`**：
   - 预先在 `themes/bocchi-mono/` 与 `.bundle-hashes/bocchi-mono.json` 构造两个“已从新版内置包移除”的旧文件：一个哈希等于 `previous`（未修改），一个被本地修改过（哈希不等于 `previous`）；调用 `DefaultThemeBundle.EnsureAsync` 后断言：未修改旧文件已被删除（及空父目录已清理），改过的旧文件被保留在磁盘且出现在返回 `edited` 列表中。
5. **`ThemeSettingsService` 单源同步测试（可加在 `ThemeCustomizationComponentTests.cs` 或新测试文件）**：
   - 磁盘已有 `state/theme-config/custom.json` 而 DB 无记录 → `EnsureSyncedAsync` 后 DB 被同步；DB 有非空配置而磁盘缺文件 → `EnsureSyncedAsync` 后磁盘文件被补写。

---

## 五、自检命令与交付回执

```bash
dotnet build Bocchi.slnx -m:1 -nr:false
dotnet test --project Tests/Bocchi.GeneratorContract.Tests/Bocchi.GeneratorContract.Tests.csproj --no-build
dotnet test --project Tests/Bocchi.Generator.Tests/Bocchi.Generator.Tests.csproj --no-build
dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build
```

交付回执需列明：新增/修改文件清单、新增与修改的测试用例清单、上述命令真实退出码与通过/失败统计。

---

## 六、实施决策与交接摘要

### 配置契约、内置包升级与启动同步

- 主题包安装、目录解析和 Dev Link 共用配置校验。配置版本缺省或空白按 1.0 处理；1.x 可用。条件使用带类型的 JSON 比较，允许十层，拒绝混合叶子与组合、空组合和错误类型。
- 管理页在每次渲染时读取表单缓冲区。字段隐藏后仍保留内存值；保存时跳过隐藏字段，保留磁盘和数据库中的原值。
- 内置包 0.4.0 按前次哈希清理旧文件及空父目录。编辑过的旧文件仍记录原哈希，后续启动持续提示。清理会跳过越界路径与符号链接。
- 合流时在 HomeServer 数据库初始化后调用 `ThemeSettingsService.EnsureSyncedAsync`。磁盘上的有效 JSON 对象覆盖数据库；损坏文件记录日志并保留；磁盘缺文件时从数据库恢复非空对象，先写临时文件再发布。同步只更新配置与时间戳，保留主题文案覆盖。
- 相关实现位于 `ThemeConfigSchema.cs`、`ThemePackageService.cs`、`ThemeResolver.cs`、`DefaultThemeBundle.cs`、`ThemeSettingsService.cs`、`ThemeSettingsService.Schema.cs`、`ThemeCustomizationView.cs`、`ThemeCustomization.razor` 与新增的 `ThemeCustomization.razor.cs`。
- 新增用例为 `ConfigurationSchema_ReadsVisibilityAndFormMetadata`、`InspectZipAsync_ChecksSchemaVersion`、`ResolveThemeAsync_ChecksVisibilityRules`、`EnsureAsync_RemovesObsoleteUntouchedFilesAndTracksLocalEdits`、`Visibility_RespondsToSwitchAndPreservesHiddenConfiguration` 与 `EnsureSyncedAsync_PrefersDiskAndRestoresMissingFiles`；原有升级用例的版本断言升至 0.4.0。分别位于第四节列出的五个测试文件。


本次工作区实测：第五节的全解构建退出 0，0 错误；GeneratorContract 23/23、Generator 117/117，均退出 0；HomeServer 222/223，退出 2，唯一失败为并行内容编辑器用例 `HomeServerSmokeTests.ContentEditor_CreatePostDraftRendersMarkdownEditor`。主题相关用例全部通过。最终合流结果以随后复验为准。

### 公共渲染引擎与内置主题

- 公共引擎向模板提供完整的内容集合及时间字段，主题自行选择显示数量和时间风格。旧 `featuredPosts` 模型由 `posts` 配合 Liquid 原生 `limit` 取代。配置文案按 schema 动态注册，原有的 `theme.config.home.tag.N` 已迁移为声明字段对应的 `theme.config.home.tags.N`。模板与回归用例均按新契约读取。
- 独立检查公共引擎及其 JavaScript 源码，未找到 `bocchi-mono`、首页私有字段、CJK 字体配置或更新时间开关等主题私有键。指南已更新通用变量、四个新过滤器、多语言配置及变长列表接线方式。
- 引擎修改涉及 `FluidStaticLiquidRenderer.cs`、`FluidStaticRenderer.cs`、`FluidStaticRenderer.ContentMapping.cs`、`FluidStaticRenderer.Input.cs`、`FluidStaticRenderer.Model.cs`、`FluidStaticTextResolver.cs`、`Runtime/fluid-static-v1.js`。内置主题修改涉及 `theme.json`、`assets/app.css`、`templates/layouts/base.liquid` 及 `templates/pages/` 下的 404、article、friends、index、notes、posts、works、standalone-page、standalone-page-about、standalone-page-faq 模板。开发文档为 `Docs/Guide_Hans/Themes/0_开发Theme的方式.md`。
- `FluidStaticRendererTests.cs` 的 `RenderAsync_RendersIndependentSchemaDrivenThemeAndWorkCategory` 使用第三方主题 `custom-demo`，覆盖声明字段注册、四个过滤器、注入防护和作品分类。新增 `RenderAsync_LocalizesCategoryTitleAndFeaturedWorkLink` 验证分类及作品链接本地化；内置主题及现有渲染回归按新契约更新。引擎执行方最终专项实测 21/21，退出 0。新增用例读取真实内置主题清单，验证日文搜索文案及切换语言后搜索控件的无障碍名称与占位文字。
- 引擎执行方在真实 Chromium 中打开生成的作品分类页，依次切换中文、英文、缺译语言及中文。分类名、作品标题和相应链接随语言切换并正确回退，第三方 Source 外链保持原地址。另一轮切换验证声明的多语言列表依次显示 1 项、2 项、0 项、1 项；0 项时容器隐藏。
