# V1_S1：数据契约加固与引擎解耦

> **外部评审签收状态：已通过（PASS — 2026-11-28）**
>
> 2026-11-28 独立外部复验通过：`dotnet build Bocchi.slnx -m:1 -nr:false` 0 错误（`Src/` 0 警告），`dotnet test --solution Bocchi.slnx --no-build` 472/472 全绿（0 失败、0 跳过），零 EF Core 迁移；3 项审查收口（Pull 临时检查点迁入 `cache/workspace-sync/`、`visibleWhen` 非法 JSON 容错与诊断透传、`CA1826` 清零）已验证关闭。

2026-11-27，总控完成 V1_S1 实施、合流与本机复验，关闭 Fix1。基线提交为 `6692f5b`，本步未引入数据库迁移。

| 最终验收命令 | 退出码 | 结果 |
| --- | ---: | --- |
| `dotnet build Bocchi.slnx -m:1 -nr:false` | 0 | 0 错误，520 条警告 |
| `dotnet test --solution Bocchi.slnx --no-build` | 0 | 五个项目共 469/469 通过，0 失败，0 跳过 |
| `git diff --check` | 0 | 通过 |

### 2026-11-28 收口复验

三项收口已完成。缓存临时目录已修复，并用真实 ZIP 验证了目标端仅有缓存时的恢复。主题定制页遇到非法 `visibleWhen` 时会保留解析器的阻塞诊断。源码中的 CA1826 警告已消除。

全量强制重编译退出 0，`Src` 源码 0 警告，691 条诊断均来自 `Tests`。`dotnet build Bocchi.slnx -m:1 -nr:false` 退出 0；`dotnet test --solution Bocchi.slnx --no-build` 全量 472/472 通过，0 失败，0 跳过。

### 合流决策

- CLI 与后台构建共用工作区快照入口，统一读取站点、语言及 Post/Work 分类。数据库初始化后同步磁盘主题配置。
- Sitemap 最终字节的 SHA-256 纳入构建指纹。仅有效 `lastmod` 变化也会触发重新构建，输出阶段复用计算指纹时的 sitemap。
- 分类新写入使用稳定 slug，既有 Post 的名称仍可读取。生成器输出 `work-categories.json`，公共引擎在缺文件时按空数组处理。主题模板使用 `posts` 与 `limit`，多语言配置键从 schema 派生。
- Git Pull 为整个工作区创建临时检查点，代价是额外磁盘空间及复制时间。成功后清理，恢复状态无法确认时保留供人工检查；Import 前的备份保存在 `backups/workspace-import/`。

分轨实施与测试见 [T1 工作区同步](./T1_Workspace权威同步与版本防线.md)、[T2 分类与 SEO](./T2_分类契约与SEO路由防线.md)、[T3 主题契约与引擎](./T3_Theme契约固化与FluidStatic解耦.md)。带语言前缀的分类链接修复及复验结果见 [Fix1 审查返工](./Fix1_审查返工.md)。

---

## 一、Step 目标

在进入媒体派生（`V1_S2`）和发布 v1.0 之前，一次性锁死不可逆的数据格式、Workspace 同步权威、内容分类与 SEO 契约，以及 `fluid-static` 公共引擎边界。

本 Step **零 EF Core 迁移**（不修改 `BocchiDbContext.cs` 或 `Data/Migrations/**`）。

---

## 二、并行轨道、模型分工与文件所有权

本 Step 包含 **3 条严格文件互斥的并行轨道**，可同时派发给 3 个 Codex 会话执行：

| 任务书 | 建议执行者 | 核心产出 | 允许修改的文件边界（严格互斥） |
| --- | --- | --- | --- |
| [`T1_Workspace权威同步与版本防线.md`](./T1_Workspace权威同步与版本防线.md) | **Sol** | `WorkspaceFormatVersion` 严格拒绝非法值；`.gitignore` 移除 `**/*.webp`；`LocalizationSettingsService`/`CategoryTreeService`/`SiteProfileSettingsService` 运行时直读/刷新文件；Git `Pull`/`Import` 接入 `formatVersion` 防线与刷新闭环（且导入备份移至 `backups/`） | `Src/Core/Bocchi.Workspace/WorkspaceFormatVersion.cs`<br>`Src/Core/Bocchi.Workspace/BocchiDataInitializer.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Services/{SiteProfileSettingsService,LocalizationSettingsService,CategoryTreeService}.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Services/Git/ContentWorkspaceRemoteService.cs`<br>`Tests/Bocchi.Workspace.Tests/{BocchiDataInitializerTests,WorkspaceFormatVersionTests}.cs`<br>`Tests/Bocchi.HomeServer.Tests/{SiteProfileSettingsServiceTests,LocalizationSettingsServiceTests,CategoryTreeServiceTests,ContentWorkspaceRemoteServiceTests}.cs` |
| [`T2_分类契约与SEO路由防线.md`](./T2_分类契约与SEO路由防线.md) | **Sol** | Post `category` 存稳定 `slug`（向下兼容 `name`）+ `LocalizedNames` 透传；Work 分类树全链路接通（`work-categories.json` + `/works/categories/{slug}/`）；顶层 Page 保留 `slug` 与语言前缀冲突防线；多语言 Atom `feed.xml` `<id>` 去重与绝对媒体 URL；Sitemap 补齐列表页与真实 `lastmod` | `Src/Core/Bocchi.ContentModel/Work.cs`<br>`Src/Core/Bocchi.Workspace/Content/Loaders/WorkLoader.cs`<br>`Src/Core/Bocchi.GeneratorContract/ContractSchemaIds.cs`<br>`Src/Core/Bocchi.Generator/ContentGraph/**`<br>`Src/Core/Bocchi.Generator/Pipeline/BuildOptions.cs`<br>`Src/Core/Bocchi.Generator/Pipeline/Stages/{BuildContentGraphStage,WriteSiteArtifactsStage}.cs`<br>`Src/Core/Bocchi.Generator/SiteArtifacts/{AtomFeedGenerator,SitemapXmlGenerator}.cs`<br>`Src/Core/Bocchi.Generator/ThemeInputs/**`<br>`Src/HomeServer/Bocchi.HomeServer/Services/ContentEditingService.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/ContentEditor.Metadata.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/ContentEditor.razor`（**仅限 Post 分类下拉值改 `Slug` 并兼容 `Name` 回显**）<br>`Tests/Bocchi.Workspace.Tests/LoaderTests.cs`<br>`Tests/Bocchi.Generator.Tests/{GeneratorPipelineEndToEndTests,GeneratorSeoOutputTests,CategoryContractTests}.cs`<br>`Tests/Bocchi.HomeServer.Tests/ContentEditorMetadataTests.cs` |
| [`T3_Theme契约固化与FluidStatic解耦.md`](./T3_Theme契约固化与FluidStatic解耦.md) | **Astra**（含模板与定制 UI） | **方案 A** 彻底剥离 `FluidStaticRenderer` 中的 `bocchi-mono` 硬编码（通用 `localizedText`/`localizedTextList` 客户端 i18n + 通用 Filters：`localize`/`inline_color`/`safe_css_color`/`url_origin` + `work-categories.json` 可选读取）；同步迁移 `bocchi-mono` 至 `0.4.0` 并修日文拼写；`config-schema.json` `schemaVersion` 校验与 `visibleWhen` 条件显隐；内置主题升级清理已删未改旧文件；Theme 配置单源同步 | `Src/Core/Bocchi.GeneratorContract/ThemeConfigSchema.cs`<br>`Src/Core/Bocchi.Generator/Theme/{ThemePackageService,ThemeResolver}.cs`<br>`Src/Themes/Bocchi.Theme.FluidStatic/**`<br>`Src/Themes/Bocchi.Themes.BuiltIn.Bundle/**`<br>`Themes/bocchi-mono/**`<br>`Src/HomeServer/Bocchi.HomeServer/Services/{ThemeSettingsService,ThemeSettingsService.Schema,ThemeCustomizationView}.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Site/ThemeCustomization.razor*`<br>`Docs/Guide_Hans/Themes/0_开发Theme的方式.md`<br>`Tests/Bocchi.GeneratorContract.Tests/ThemeContractTests.cs`<br>`Tests/Bocchi.Generator.Tests/{FluidStaticRendererTests,DefaultThemeBundleUpgradeTests,ThemePackageServiceTests,ThemeResolverTests}.cs`<br>`Tests/Bocchi.HomeServer.Tests/{ThemeCustomizationComponentTests,ThemeCjkFontSettingTests}.cs` |

> **关键协同规则**：
> 1. **公共组合根隔离**：三条轨道**严禁修改** `Src/HomeServer/Bocchi.HomeServer/Build/BuildOrchestrator.cs`、`Src/HomeServer/Bocchi.HomeServer/Services/HomeServerSetupService.cs`、`Src/HomeServer/Bocchi.HomeServer/Data/BocchiDbContext.cs`、`Src/HomeServer/Bocchi.HomeServer/Data/Migrations/**` 与 `AGENTS.md`。
> 2. **禁止跨轨越界**：任何轨道不得修改另两条轨道的专属文件；T2 与 T3 通过 T2 新增的 `BuildOptions.WorkCategories` / `work-categories.json` 契约解耦，T3 在 `FluidStaticRenderer.Input.cs` 中按可选读取处理（文件不存在时视为空数组），保证 T2/T3 可独立编译自测。
> 3. **禁止阅读 `**/Vibe/`**：全员严禁读取或引用各处 `Vibe/` 目录。

---

## 三、合流接线清单（Integration Wiring）

以下是本步的合流接线与验收清单。最终结果见页首。

1. **`Src/HomeServer/Bocchi.HomeServer/Build/BuildOrchestrator.cs`**：
   - 在 `AddLocalizationSnapshotAsync` 中：
     - 调用 T1 新增的 `siteProfileSettings.ReloadFromWorkspaceIfValidAsync(cancellationToken)`（确保外部编辑或 `git pull` 后的 `site.yaml` 生效，且若 `site.yaml` 损坏或 `formatVersion` 过高则及时阻断）；
     - 调用 T1 新增的 `categoryTree.GetBuildWorkCategoriesAsync(cancellationToken)`，将结果写入 T2 新增的 `BuildOptions.WorkCategories`（连同 `PostCategories`）。
2. **`Src/HomeServer/Bocchi.HomeServer/Services/HomeServerSetupService.cs`**：
   - 在 `EnsureDatabaseAsync` 中接入 T3 新增的 `ThemeSettingsService.EnsureSyncedAsync(cancellationToken)`（注意先注入 `ThemeSettingsService` 并确认启动顺序在数据库迁移之后）。
3. **跨轨端到端核验**：
   - 核对 `Tests/Bocchi.Generator.Tests/GeneratorPipelineEndToEndTests.cs` 与 `FluidStaticRendererTests.cs` 在 `work-categories.json` 存在时的完整输出（包括 `/works/categories/{slug}/index.html`、`bocchi-mono` 渲染与多语言切换）。
4. **全量本机自检**（遵循 MTP 参数规则）：
   ```bash
   dotnet build Bocchi.slnx -m:1 -nr:false
   dotnet test --solution Bocchi.slnx --no-build
   ```

---

## 四、Step 总验收标准

合流后需同时满足：

1. **全量构建与测试全绿**：`dotnet build Bocchi.slnx -m:1 -nr:false` 0 错误；`dotnet test --solution Bocchi.slnx --no-build` 全部通过、0 失败、无非法跳过。
2. **T1 权威同步与版本防线**：
   - `formatVersion: "abc"` / `"2.0"` / `0` 被明确拒绝且不覆写 `site.yaml`；
   - `workspace/.gitignore` 不包含 `**/*.webp`；
   - 运行期内直接改写磁盘上的 `site.yaml`/`localization.yaml`/`categories.yaml`，随后的 `GetBuild*Async` / 构建立即拿到最新文件值而非旧 DB 投影，且坏文件仍拒绝构建；
   - `ContentWorkspaceRemoteService` `ImportExistingAsync` / `PullFastForwardAsync` 遇到过高或非法 `formatVersion` 会阻断/回滚且不破坏原数据；成功导入/拉取后 DB 投影与扫描索引同步刷新；导入前备份落在 `<data>/backups/workspace-import/` 而非 `state/`。
3. **T2 分类契约与 SEO 防线**：
   - Post 编辑器写 `slug`，老文章写 `name` 可正确回显与构图，改分类显示名不产生幽灵分类；`post-categories.json` 与 `work-categories.json` 均输出 `localizedNames`；
   - Work 分类全链路打通（`Work.Category` → `WorkLoader` → `ContentGraph` → `work-categories.json` & `works.json`）；
   - Page slug 拦截 `search`/`404`/`feed.xml` 等保留路由及已启用语言代码；
   - 多语言 Post 的 `feed.xml` `<entry><id>` 严格唯一，正文 `/media/...` 图片地址转为绝对 URL；`sitemap.xml` 包含列表页、Work 分类页与真实文件修改时间 `<lastmod>`。
4. **T3 Theme Contract 与 `fluid-static` 解耦**：
   - 构造一个完全不含任何 `bocchi-mono` 键名的第三方 `fluid-static` 主题即可完整渲染并自动获得 `localizedText`/`localizedTextList` 客户端切换；
   - `safe_css_color`、`url_origin`、`inline_color` 负向安全测试通过；
   - `bocchi-mono` 迁移至新通用契约（`0.4.0`），日文拼写已修正，所有既有端到端页面、双时区、搜索与多语言切换测试通过；
   - `config-schema.json` `schemaVersion` 非 `1.x` 被拒绝；`visibleWhen` 在定制 UI 正确控制显隐；
   - `DefaultThemeBundle.EnsureAsync` 自动清理未修改的已删除旧文件、保留用户改过的旧文件；`ThemeSettingsService.EnsureSyncedAsync` 完成磁盘与 DB 双向兜底对齐。
