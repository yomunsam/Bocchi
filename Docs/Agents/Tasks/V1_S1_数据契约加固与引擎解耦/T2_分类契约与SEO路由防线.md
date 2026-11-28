# T2：分类契约与 SEO 路由防线

- **所属 Step**：`V1_S1_数据契约加固与引擎解耦`
- **推荐执行者**：**Sol**
- **迁移所有权**：**无**（禁止修改 `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **并行约束**：严禁修改 `BuildOrchestrator.cs`、`HomeServerSetupService.cs`、`BocchiDataInitializer.cs`、`WorkspaceFormatVersion.cs`、`SiteProfileSettingsService.cs`、`CategoryTreeService.cs`、`Src/Themes/**`、`Themes/**` 及 `AGENTS.md`。

---

## 一、任务目标

锁死内容分类、URL 冲突校验与站点 SEO 输出在 v1.0 之后不可逆转的核心契约：
1. Post `category` 改存稳定 `slug`（兼容历史 `name`），并将分类树 `LocalizedNames` 透传给 Theme；
2. 接通 **Work 分类树**全链路（ContentModel → WorkLoader → ContentGraph → `work-categories.json` & `works.json`）；
3. 补齐顶层 Page 保留 `slug` 及与站点启用语言前缀冲突防线；
4. 修复多语言 Atom `feed.xml` 的 `<id>` 碰撞与相对媒体地址失效问题，补齐 `sitemap.xml` 列表页、Work 分类页与真实 `lastmod`。

---

## 二、详细需求

### 2.1 Post `category` 存稳定 `slug` 与 `LocalizedNames` 透传

1. **后台编辑器（`ContentEditor.Metadata.cs`、`ContentEditor.razor`）**：
   - `CategoryOption` 调整为 `CategoryOption(string Slug, string Name, int Depth)`；
   - `ContentEditor.razor` 中 Post 分类下拉框的 `<option value="@category.Slug">@CategoryOptionLabel(category)</option>` 改为写入稳定 `Slug`；
   - **向下兼容老文章**：`LoadMetadataFromYaml` / 下拉匹配时，如果现有文章 frontmatter 里存的是历史 `Name`（且能唯一或优先按 `Slug`、其次按 `Name` 匹配到 `_postCategories` 节点），则将 `_category` 规范回显为对应 `Slug`（注意：若既不是任何已知 `Slug` 也不是任何已知 `Name`，则保持原值并在界面按 `CategoryUnavailable` 提示，不悄然丢掉用户原值）；
   - `ContentEditor.Metadata.cs` 中若已进入 Work 分类（见 2.2），同步确认 Work 元数据在本文档范围内只做最低限度必要适配（如不涉及完整 Work 表单重构——完整 Work 表单在 `V1_S2`，但不可破坏现有 YAML 未知字段保留规则，保证编辑 Work 时不会把手写或已存在的 `category` 字段丢掉！）。

2. **内容图与 Theme 输入（`ContentGraphBuilder.cs`、`GraphTypes.cs`、`ThemeInputWriter.cs`、`InputModels.cs`）**：
   - `BuildPostCategoryLookup` 建立确定性查找表：**优先索引全部节点的 `Slug`**，再对未占用的 key 补充索引节点 `Name`（大小写不敏感）。这样：
     - 新文章写入 `category: essays` 直接精确命中；
     - 老文章写入 `category: 随笔` 依然兼容命中；
     - 当管理员将分类名从 `"随笔"` 改为 `"生活随笔"`（保持 `slug: essays`）时，写入 `slug` 的文章不再脱钩产生幽灵分类。
   - `GraphPostCategory` 新增 `public IReadOnlyDictionary<string, string>? LocalizedNames { get; init; }`；
   - `ContentGraphBuilder` 中的 `NormalizePostCategoryNodes` 必须保留 `BuildCategoryNode.LocalizedNames` 并透传到 `GraphPostCategory.LocalizedNames`；
   - `PostCategoryInput`（`InputModels.cs`）新增 `public IReadOnlyDictionary<string, string>? LocalizedNames { get; init; }`，并在 `ThemeInputWriter` 中写入 `post-categories.json`。

### 2.2 Work 分类树全链路接通

1. **模型与解析（`Work.cs`、`WorkLoader.cs`）**：
   - `Src/Core/Bocchi.ContentModel/Work.cs` 新增 `public string? Category { get; init; }`；
   - `Src/Core/Bocchi.Workspace/Content/Loaders/WorkLoader.cs` 读取 `YamlAccess.GetString(mapping, "category")` 并写入 `Work.Category`。
2. **URL 与 ContentGraph（`SiteUrlResolver.cs`、`ContentGraph.cs`、`GraphTypes.cs`、`ContentGraphBuilder.cs`、`BuildOptions.cs`、`BuildContentGraphStage.cs`）**：
   - `SiteUrlResolver` 新增 `WorkCategoryUrl(string slug)`，固定返回 `/works/categories/{slug}/`；
   - `GraphWork` 新增 `public string? Category { get; init; }` 与 `public string? CategorySlug { get; init; }`；
   - `ContentGraph` 新增 `public IReadOnlyList<GraphPostCategory> WorkCategories { get; init; } = [];`（复用同形 `GraphPostCategory` 或如结构完全一致可复用类型；注意**不得破坏既有 `GraphPostCategory` 公开类型名与字段签名**；若为清晰起见新增同形 `GraphWorkCategory` 也可，但建议检查简洁性，避免重复复制两遍相同的递归构树/查表逻辑，内部用共享 helper）；
   - `BuildOptions` 与 `ContentGraphOptions` 新增 `public IReadOnlyList<BuildCategoryNode> WorkCategories { get; init; } = [];`；
   - `BuildContentGraphStage` 将 `session.Options.WorkCategories` 传入 `ContentGraphOptions.WorkCategories`；
   - `ContentGraphBuilder.Build` 按与 Post 相同的规则解析 `Work.Category` → `Work.CategorySlug` 并构建 `WorkCategories`（含 `Count`、`LocalizedNames`、`Children`、未配置分类自动派生为根节点）。
3. **Theme Contract 输入（`ContractSchemaIds.cs`、`InputModels.cs`、`ThemeInputWriter.cs`）**：
   - `ContractSchemaIds` 新增 `public const string WorkCategories = Base + "work-categories.json";`；
   - `WorkInput` 新增 `public string? Category { get; init; }` 与 `public string? CategorySlug { get; init; }`；
   - `ThemeInputWriter.Build` 输出 `work-categories.json`（使用 `ContractSchemaIds.WorkCategories` 和与 `post-categories.json` 一致的节点格式）；
   - 保持 `Navigation` target 向后兼容：在 `ThemeInputWriter` 的 `ResolveNavigationHref` / `ResolveNavigationFallbackLabel` 中可选支持 `"workCategory"` target（查 `WorkCategories`），不影响既有 `"builtin"` / `"page"` / `"themePage"` / `"postCategory"` 行为。

### 2.3 顶层 Page 保留 Slug 与语言前缀冲突防线

- `ContentEditingService.cs`：
  - 扩充 `ReservedTopLevelPageSlugs`：`search`、`404`、`feed.xml`、`sitemap.xml`、`robots.txt`、`search-index.json`、`.well-known`（保留所有已有条目）。
  - 在 `ValidatePageSlug` 中校验：**独立页面 `slug` 不得与当前站点启用语言代码冲突**（例如已启用 `en-US` 时，不允许创建 `slug: en-us` 的页面，因为多语言 URL 策略为 `/{lang}/...`）。注意：`ContentEditingService` 可通过注入 `LocalizationSettingsService`（如作为可选构造函数参数或读取 `workspace/site/localization.yaml`——注意不要把 EF Core 跨层硬耦合进无法测试的地方；`ContentEditingService` 本身就在 `Bocchi.HomeServer`，若构造参数新增 `LocalizationSettingsService? = null` 或直接从 `_layout.Workspace.LocalizationFile` 读取启用语言代码，不仅零破坏既有单测构造，还能以 workspace 权威文件为准！推荐直接从 `_layout.Workspace.LocalizationFile` 与 `SiteSettingsFile` 读取，零额外依赖）。
- `ContentGraphBuilder.cs`：
  - 在 `BuildPages`（以及整体站点 URL 汇总时）增加兜底校验：如果任何非主语言的语言前缀与某个 Page 的顶层 `SiteRelativeUrl`（如 `/en-US/` 与 `/en-us/`）或保留顶级路径冲突，`EnsureUniqueSiteUrls` / 构图校验必须抛出 `ContentGraphException`。

### 2.4 Atom `feed.xml` 与 `sitemap.xml` 契约修复

1. **`AtomFeedGenerator.cs`**：
   - **唯一 `<id>`**：主语言（`string.Equals(post.Language, graph.Site.Settings.Language, StringComparison.OrdinalIgnoreCase)`）保持 `tag:{host},{published.UtcDateTime:yyyy-MM-dd}:posts/{post.Year}/{post.Slug}`（保护老订阅者不重复）；**非主语言 variant** 必须附带语言后缀：`tag:{host},{published.UtcDateTime:yyyy-MM-dd}:posts/{post.Year}/{post.Slug}@{post.Language}`；
   - 为每条 `<entry>` 写入 `xml:lang="{post.Language}"`（使用 `writer.WriteAttributeString("xml", "lang", null, post.Language)`）；
   - **外置阅读器媒体/相对链接解析**：在 `<feed>` 根元素或 `<content>` 元素补充 `xml:base="{siteUrl}"`，**同时**把 `post.BodyHtml` 中的站点根相对 `src="/..."` / `href="/..."`（排除 `//`）替换为基于 `graph.Site.NormalizedBaseUrl` 的绝对 URL（注意只作用于 `AtomFeedGenerator` 的输出副本，不得污染 `GraphPost.BodyHtml`）。
2. **`SitemapXmlGenerator.cs` & `WriteSiteArtifactsStage.cs`**：
   - 在 `SitemapXmlGenerator.Build` 中补齐内容列表页 URL：`/posts/`、`/works/`、`/notes/`、`/friends/`；
   - 补齐 `WorkCategories` 树的所有分类页 URL（`/works/categories/{slug}/`）；
   - 在 `WriteSiteArtifactsStage.cs` 中传入真实的 `sourceMtimeProvider`（根据 `session.Scan` 中对应 `PageDocument`、`WorkDocument`、`PostDocument`、`NoteDocument` 的 `Location.AbsolutePath` 读取 `File.GetLastWriteTimeUtc`，不再传递 `_ => null`）。

---

## 三、文件边界与禁改区

- **允许修改**：
  - `Src/Core/Bocchi.ContentModel/Work.cs`
  - `Src/Core/Bocchi.Workspace/Content/Loaders/WorkLoader.cs`
  - `Src/Core/Bocchi.GeneratorContract/ContractSchemaIds.cs`
  - `Src/Core/Bocchi.Generator/ContentGraph/**`
  - `Src/Core/Bocchi.Generator/Pipeline/BuildOptions.cs`
  - `Src/Core/Bocchi.Generator/Pipeline/Stages/{BuildContentGraphStage,WriteSiteArtifactsStage}.cs`
  - `Src/Core/Bocchi.Generator/SiteArtifacts/{AtomFeedGenerator,SitemapXmlGenerator}.cs`
  - `Src/Core/Bocchi.Generator/ThemeInputs/**`
  - `Src/HomeServer/Bocchi.HomeServer/Services/ContentEditingService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/ContentEditor.Metadata.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/ContentEditor.razor`（**仅限 Post 分类下拉值改用 `category.Slug` 并兼容 `Name` 回显**）
  - `Tests/Bocchi.Workspace.Tests/LoaderTests.cs`
  - `Tests/Bocchi.Generator.Tests/{GeneratorPipelineEndToEndTests,GeneratorSeoOutputTests,CategoryContractTests}.cs`
  - `Tests/Bocchi.HomeServer.Tests/ContentEditorMetadataTests.cs`
- **严格禁止修改**：
  - `Src/HomeServer/Bocchi.HomeServer/Build/BuildOrchestrator.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/{HomeServerSetupService,SiteProfileSettingsService,LocalizationSettingsService,CategoryTreeService,ThemeSettingsService}.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/Git/**`
  - `Src/Core/Bocchi.Workspace/{WorkspaceFormatVersion,BocchiDataInitializer}.cs`
  - `Src/Themes/**`、`Themes/**`、`Src/HomeServer/Bocchi.HomeServer/Data/**`、`AGENTS.md`

---

## 四、测试要求（含真实负向断言）

1. **`LoaderTests.cs`**：验证 `WorkLoader` 读取 `category` 字段以及缺省时为 `null`。
2. **`CategoryContractTests.cs` / `GeneratorPipelineEndToEndTests.cs`**：
   - **改名兼容与防脱钩测试**：文章写 `category: essays`，分类树节点 `Name = "生活随笔"`、`Slug = "essays"`、`LocalizedNames = { "en-US": "Essays" }`；构图后 `GraphPost.CategorySlug == "essays"`、`PostCategories` 中 `essays` 计数为 `1` 且不生成幽灵分类；`post-categories.json` 输出 `localizedNames`；同时老文章写 `category: 生活随笔` 仍能命中 `essays`；
   - **Work 分类端到端测试**：`Work` 写 `category: web-apps`，注入 `WorkCategories` 后产出 `works.json`（含 `categorySlug`）与 `work-categories.json`（含层级计数与 `localizedNames`）；未配置的 Work `category` 派生为根节点。
3. **`ContentEditorMetadataTests.cs`**：
   - 验证打开写着旧 `Name`（如 `随笔`）的文章时回显选中对应 `Slug`，保存后 frontmatter 写入稳定 `Slug`；
   - 验证 `ContentEditingService.ValidatePageSlug` / `ValidateNewUrlSlug` 拒绝 `search`、`404`、`feed.xml` 等保留段以及当前 `localization.yaml` 中已启用的语言代码（如 `en-us`）。
4. **`GeneratorSeoOutputTests.cs`**：
   - 多语言同一 Post（`zh-CN` 与 `en-US`）在 `feed.xml` 中产出两条不同 `<id>` 的 `<entry>`（均带 `xml:lang`），且正文 `<img src="/media/...">` 已被改写为基于 `BaseUrl` 的绝对 URL；
   - `sitemap.xml` 包含 `/posts/`、`/works/`、`/notes/`、`/friends/`、Work 分类页 URL，且未写 `updatedAt` 的 Page/Work 拥有真实文件修改时间产生的 `<lastmod>`；
   - 负向测试：Page slug 与非主语言前缀路径冲突时 `ContentGraphBuilder.Build` 抛出 `ContentGraphException`。

---

## 五、自检命令与交付回执

```bash
dotnet build Bocchi.slnx -m:1 -nr:false
dotnet test --project Tests/Bocchi.Workspace.Tests/Bocchi.Workspace.Tests.csproj --no-build
dotnet test --project Tests/Bocchi.Generator.Tests/Bocchi.Generator.Tests.csproj --no-build
dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build
```

交付回执需列明：新增/修改文件清单、新增与修改的测试用例清单、上述命令真实退出码与通过/失败统计。

---

## 六、实施决策与交接摘要

### 实施决策与合流

- Post 和 Work 共用分类解析逻辑，各自维护独立的树、稳定 slug 和派生节点。先遍历整棵树注册 slug，再按输入顺序补充旧显示名称。计数统计直接归入该节点的内容版本，子节点提供各自的计数。
- `work-categories.json` 使用 v1 envelope，`data` 是与 `post-categories.json` 同形的数组。每个节点包含 `name`、`slug`、`siteRelativeUrl`、`count`、`children`，配置过翻译的节点还包含 `localizedNames`。`works.json` 记录原始 `category` 及匹配出的 `categorySlug`。生成器每次发出该数组并校验产物存在，FluidStatic 由 T3 按可选输入读取。总控已从 HomeServer 组合根将 `GetBuildWorkCategoriesAsync` 的快照填入 `BuildOptions.WorkCategories`。菜单继续使用原有导航目标契约。
- 页面编辑服务和生成器共用固定路由清单。编辑服务在 slug 规范化前检查带句点的保留文件名，并直接读取工作区语言声明。生成器占用配置中已启用的非主语言前缀，也占用实际生成的翻译版本所使用的前缀，再集中检查内容与分类页 URL。编辑器拒绝已启用的主语言代码，生成器按实际无前缀路由策略校验非主语言。
- Atom 保留主语言订阅 ID，翻译项 ID 增加语言后缀。Atom 内复制并改写 HTML 的站点根相对链接，支持带部署子路径的 BaseUrl。
- Sitemap 按内容版本读取各自的源文件修改时间。Post 显式声明的 `updatedAt` 优先，Post 和 Note 的发布日期可作为兜底。指纹阶段提前生成 sitemap，把最终字节的 SHA-256 纳入指纹，输出阶段复用同一次会话的产物。仅修改有效文件时间也会触发完整构建。
- Astra 完成 T2 编辑器部分，包括 `ContentEditor.razor`、`ContentEditor.Metadata.cs`、`ContentEditor.State.cs`、`ContentEditorMetadataTests.cs`。Post 下拉选项使用 slug，兼容旧名称与未知分类提示。Work 原有的 `category` 和其他未知 YAML 字段继续保留。

### 文件与测试证据

| 路径 | 变动 |
| --- | --- |
| `Src/Core/Bocchi.ContentModel/Work.cs`、`Src/Core/Bocchi.Workspace/Content/Loaders/WorkLoader.cs` | 作品可选分类字段与解析 |
| `Src/Core/Bocchi.Generator/ContentGraph/{ContentGraph,ContentGraphBuilder,GraphPost,GraphTypes,SiteUrlResolver}.cs` | 共用分类树、分类路由、源文件路径、冲突校验 |
| `Src/Core/Bocchi.Generator/Pipeline/BuildOptions.cs`、`Src/Core/Bocchi.Generator/Pipeline/Stages/{BuildContentGraphStage,ComputeFingerprintStage,ValidateOutputStage,WriteSiteArtifactsStage}.cs` | 注入 Work 分类快照与语言、复用 sitemap 产物并纳入指纹、校验主题输入完整性 |
| `Src/Core/Bocchi.Generator/SiteArtifacts/{AtomFeedGenerator,SitemapXmlGenerator}.cs` | 多语言订阅 ID、绝对链接、列表页和分类页、内容时间 |
| `Src/Core/Bocchi.GeneratorContract/ContractSchemaIds.cs`、`Src/Core/Bocchi.Generator/ThemeInputs/{Models/InputModels,ThemeInputWriter}.cs` | v1 主题输入及分类字段映射 |
| `Src/HomeServer/Bocchi.HomeServer/Services/ContentEditingService.cs` | 编辑、创建与改名的保留路由校验 |
| `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/{ContentEditor.razor,ContentEditor.Metadata.cs,ContentEditor.State.cs}`、`Tests/Bocchi.HomeServer.Tests/ContentEditorMetadataTests.cs` | Astra 实施的编辑器与服务校验回归 |
| `Tests/Bocchi.Workspace.Tests/LoaderTests.cs`、`Tests/Bocchi.Generator.Tests/{CategoryContractTests,GeneratorPipelineEndToEndTests,GeneratorSeoOutputTests}.cs` | 加载、分类契约、生成器端到端与 SEO 回归 |
| 本任务书 | 决策、分工与实测回执 |

- `WorkLoader_ReadsOptionalCategory` 验证有字段和缺省的两种输入。
- 新增的 `CategoryContractTests.PostCategory_PrefersAllSlugsOverNamesAndSurvivesRename` 验证 slug、大小写、旧名称、跨节点名称碰撞、正确计数和翻译输出。
- `WorkCategories_FlowFromFrontmatterToThemeInputAndRenderedPages` 从工作区 Markdown 验证分类输入、子树计数、翻译名、未配置分类派生与两张真实分类页的内容过滤。`FullBuild_ProducesAllRequiredArtifacts_AndPersistsBuildRun` 增加必需产物断言。
- `Atom_UsesStableLanguageSpecificIdsAndAbsoluteBodyUrls` 检查同日期、同 slug 的主语言与英语条目、`xml:lang`、部署子路径、相对链接边界和主题正文。`Sitemap_TracksVariantSourceTimesAndRebuildsWhenOnlyMtimeChanges` 检查四种源文档与翻译的时间、列表及 Work 分类页、修改时间触发重建、稳定输入恢复短路。`ContentGraph_RejectsReservedRoutesAndLanguagePrefixes` 直接断言构图失败。
- `BocchiMonoTheme_LocalizesChromeFromThemeContext` 和 `BocchiMonoTheme_UsesThemeHomeCopyAndSiteMetaSeparately`迁移到 `theme.config.home.tags.0`，同时验证 SSR 和客户端 i18n 数据。`BocchiMonoTheme_ExecutesWorkspaceFluidTemplate` 以 `posts` 驱动自定义模板并验证实际 HTML。
- Astra 的 `PostCategory_LoadsAndSavesStableSelection`、`WorkMetadata_PreservesCategoryAndUnknownFields`、`PageSlug_RejectsReservedRoutesAndEnabledLanguages` 验证编辑器及公开服务校验入口。总控的 `ContentEditor_CreatePostDraftRendersMarkdownEditor` 同时验证渲染后的下拉选项用 slug 保存，并显示名称。


### 验收命令与实测结果

| 命令 | 退出码 | 结果 |
| --- | --- | --- |
| `dotnet build Bocchi.slnx -m:1 -nr:false` | 0 | 最终增量构建成功，0 错误、0 警告 |
| `dotnet test --project Tests/Bocchi.Workspace.Tests/Bocchi.Workspace.Tests.csproj --no-build` | 0 | 53 通过、0 失败、0 跳过 |
| `dotnet test --project Tests/Bocchi.Generator.Tests/Bocchi.Generator.Tests.csproj --no-build` | 0 | 118 通过、0 失败、0 跳过 |
| `dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build` | 0 | 242 通过、0 失败、0 跳过 |
| `git diff --check` | 0 | 无空白错误 |

默认沙箱内的 MTP 运行器无法绑定本机命名管道，三次测试命令均以 134 退出。表中结果来自允许使用本机命名管道后的复验。HomeServer 首轮的旧显示名断言和随后未考虑 Blazor scope 属性的断言各失败一次，合流后的断言同时检查稳定 slug 和显示名，并允许框架生成的属性。

### T3 合流历史记录（2026-11-27）

合流复审发现，带语言前缀的 Work 详情曾因 Liquid `item.categoryUrl` 按 URL 前缀判断内容类型而误链到 Post 分类。Astra 已修复该字段映射。修复后，第三方主题英文 Work/Post 专项复验通过 21/21，整步复验通过 469/469。详见 [Fix1 审查返工](./Fix1_审查返工.md)。
