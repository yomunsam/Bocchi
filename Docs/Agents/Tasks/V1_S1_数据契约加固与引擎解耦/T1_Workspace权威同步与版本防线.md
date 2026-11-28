# T1：Workspace 权威同步与版本防线

- **所属 Step**：`V1_S1_数据契约加固与引擎解耦`
- **推荐执行者**：**Sol**
- **迁移所有权**：**无**（禁止修改 `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **并行约束**：严禁修改 `BuildOrchestrator.cs`、`HomeServerSetupService.cs`、`ContentGraph/**`、`Theme/**`、`FluidStatic/**`、`Razor` 页面及 `AGENTS.md`。

---

## 一、任务目标

锁死 **workspace 作为单一事实源** 在运行时的全链路行为，堵住三类长期兼容性与数据丢失漏洞：
1. 修复 `WorkspaceFormatVersion` 对非法版本值静默回退为 `1` 的隐患；
2. 移除 `workspace/.gitignore` 中误忽略用户原始 `.webp` 图片的规则；
3. 让 `SiteProfileSettingsService`、`LocalizationSettingsService`、`CategoryTreeService` 在进程运行期间也能实时以磁盘 YAML 为准刷新快照（构建和远程拉取不再吃到过期的 SQLite 投影），并让 Git `Pull` / `Import` 接入 `formatVersion` 防线与重扫刷新，同时把导入前备份从 `state/` 移入 `backups/`。

---

## 二、详细需求

### 2.1 `WorkspaceFormatVersion` 严格解析（`Src/Core/Bocchi.Workspace/WorkspaceFormatVersion.cs`）

- 现状：`ReadFormatVersion` 在 `formatVersion` 存在但解析失败（如 `"2.0"`、`"abc"`、`0`、`-1`、或非标量 mapping/sequence）时静默返回 `DefaultWhenMissing`（`1`）。
- 要求：
  - **字段缺失或标量为空白**：保持现有向后兼容语义，视为 `DefaultWhenMissing`（`1`）；
  - **字段存在但非正整数**（如 `"2.0"`、`"abc"`、`0`、`-5`、YAML 序列/映射）：`TryReadFromYamlText` / `TryReadFromFile` 必须返回 `false`（或在严格读取接口明确报错）；
  - `EnsureExistingFileAllowsWrite` 与 `SiteProfileSettingsService.EnsureAsync` 遇到无法解析或非正整数的 `formatVersion` 时必须明确拒绝写入与灌库（不要默默当成版本 `1` 覆盖磁盘）。
  - 检查 `SiteSettingsLoader` 是否有重复读取逻辑（当前已调用 `WorkspaceFormatVersion.ReadFormatVersion`），如有需要可提供清晰的区分“缺失”与“格式非法”的方法（例如 `TryReadFormatVersion(YamlMappingNode root, out int formatVersion)`），确保 `SiteSettingsLoader` 对非法 `formatVersion` 也报告 `SITE_FORMAT_VERSION_INVALID`。

### 2.2 修复 `workspace/.gitignore`（`Src/Core/Bocchi.Workspace/BocchiDataInitializer.cs`）

- 现状：`DefaultContentGitIgnore` 第 122 行包含 `**/*.webp`，违反 `Docs/Architecture.md §3.2`“不能因为扩展名是 webp 就视为派生产物”的原则，导致用户上传的原始 `.webp` 媒体被 Git 忽略。
- 要求：
  - 从 `DefaultContentGitIgnore` 中删除 `**/*.webp` 这一行；
  - 保留 `**/*.thumb.*`、`**/*.preview.*`、`**/.cache/` 以及操作系统/编辑器临时文件忽略规则。

### 2.3 Workspace 权威文件的运行时实时同步（`HomeServer/Services/`）

现状：`EnsureAsync()` 只在应用启动时调用一次。进程运行期间，若用户外部编辑 YAML 或执行 `git pull`，`LocalizationSettingsService.GetBuildLocalizationOptionsAsync()` 与 `CategoryTreeService.GetBuildPostCategoriesAsync()` 校验磁盘 YAML 合法后，紧接着调用 `GetAsync()` **读取的仍是 SQLite 旧投影**，导致构建仍产出旧配置。

请改造以下三个服务：

1. **`LocalizationSettingsService.cs`**：
   - 在 `GetBuildLocalizationOptionsAsync(CancellationToken)` 中：
     - 若 `localization.yaml` 存在且非空：先用 `TryLoadFromFile` 解析并校验；校验失败仍直接抛出 `InvalidOperationException` 拒绝构建；校验成功时若需要写回规范化结果（`needsWriteBack`）则写回 YAML，同步更新 DB 投影与 `site.yaml` 的 `language`（与 `EnsureAsync` 语义一致），并**直接基于文件解析出的最新 `LocalizationSettingsView` 构造 `BuildLocalizationOptions` 返回**，严禁返回过期 DB 投影。
     - 若 `localization.yaml` 不存在或为空：沿用 `EnsureAsync` 的导出/默认逻辑后返回。
   - 同时检查 `GetAsync()` / 后台读取：可提供或保持 `EnsureAsync()` 幂等可重复调用（在 `ReloadFromWorkspaceIfValidAsync` 场景下安全同步 DB 投影）。

2. **`CategoryTreeService.cs`**：
   - 在 `GetBuildPostCategoriesAsync(CancellationToken)` 中：
     - 若 `categories.yaml` 存在且非空：直接以 `TryLoadTreesFromFile` 解析并校验（失败直接抛错拒绝构建），校验通过后写回规范化结果（如有 `needsWriteBack`）并同步刷新 DB 投影，然后**直接基于文件最新树构造 `IReadOnlyList<BuildCategoryNode>`**。
   - **新增 `GetBuildWorkCategoriesAsync(CancellationToken)`**（为 T2/合流接通 Work 分类树提供数据）：
     - 行为与 `GetBuildPostCategoriesAsync` 对称，返回 `ContentKind.Work` 对应的 `IReadOnlyList<BuildCategoryNode>`（同样以 `categories.yaml` 为权威且保留 `LocalizedNames`）。

3. **`SiteProfileSettingsService.cs`**：
   - 现状仅启动时调用 `EnsureAsync`，且当 `site.yaml` 被外部修改或 `git pull` 后没有运行时同步入口。
   - **新增 `ReloadFromWorkspaceIfValidAsync(CancellationToken)`**（将在合流阶段接入 `BuildOrchestrator`）：
     - 若 `site.yaml` 存在且非空：严格检查 `formatVersion`（非法或 `> Current` 时直接抛出 `InvalidOperationException` 拒绝继续）；然后重新解析并同步 DB `SiteProfileSettings` 投影；
     - 文件缺失时不做破坏性写入（沿用 `EnsureAsync` 逻辑）。

### 2.4 Git Pull / Import 版本防线、状态刷新与备份位置修正（`ContentWorkspaceRemoteService.cs`）

现状问题：`ImportExistingAsync` 与 `PullFastForwardAsync` 完成后既不校验远端 `site.yaml` `formatVersion`，也不刷新设置投影与扫描索引；且 `CreateWorkspaceBackupPath` 将导入备份放到了 `state/workspace-import-backups/` 下，会被 `DataBackupService` 当作 `state/` 运行数据打包进每次全量备份。

改造要求：
1. **注入依赖**：在 `ContentWorkspaceRemoteService` 构造函数中直接注入 `SiteProfileSettingsService`、`LocalizationSettingsService`、`CategoryTreeService` 与 `ContentScanner`（均为 Scoped 服务，注意同步调整相关单元测试构造参数）。
2. **备份目录迁移**：`CreateWorkspaceBackupPath()` 改为 `Path.Combine(_layout.BackupsDirectory, "workspace-import", stamp)`（脱离 `state/` 目录，避免全量备份滚雪球）。
3. **`ImportExistingAsync` 闭环**：
   - 克隆完成后、提交成功状态前，立即检查新 workspace 的 `site.yaml` `formatVersion`（使用 `WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(_layout.Workspace.SiteSettingsFile)`，如非法或 `> Current` 则抛异常，触发 `catch` 中的 `RestoreWorkspaceBestEffort(workspaceRoot, backupPath)` 完整恢复原 workspace 并把失败摘要写入记录）；
   - 校验通过后，依次同步设置投影（`SiteProfileSettings.EnsureAsync`、`LocalizationSettings.EnsureAsync`、`CategoryTree.EnsureAsync`）并执行 `Scanner.ScanAsync` 刷新 `ContentFiles`/`ContentItems` 索引；
   - 注意：若远端仓库只有 `site.yaml` 没有 `categories.yaml`/`localization.yaml`，`EnsureAsync` 的行为需确保不误用“旧本地 DB 中的其他站点分类/语言”反向导出覆盖新导入的站点——建议在 `ImportExistingAsync` 成功同步前，或通过刷新逻辑谨慎处理（至少确保以新克隆的文件为准，若新仓库缺少 `categories.yaml`/`localization.yaml` 时不被旧 DB 残留污染，可在导入校验通过后清理或重置旧 `CategoryTrees`/`LocalizationSettings`/`SiteProfileSettings` 投影再调用 `EnsureAsync`，或者明确文档化；**推荐：导入新仓库校验通过后先清理旧设置投影，再跑 `EnsureAsync` 从新 workspace 灌库**）。
4. **`PullFastForwardAsync` 闭环**：
   - 记录 pull 前本地 `HEAD`（或通过 `IContentRepository` 状态拿到 pull 前 SHA）；
   - pull 完成后校验 `site.yaml` `formatVersion`：若远端拉入了不兼容的更高版本或非法 `formatVersion`，拒绝同步投影并记录明确失败状态（尽量回退或阻断在错误态并提示升级 Bocchi）；
   - 校验通过后刷新三份站点设置投影并执行 `Scanner.ScanAsync`。
5. **日志/错误脱敏**：`SanitizeMessage` 复用 `PublishSecretSanitizer.Sanitize(message, credential?.Secret)`，确保远端 HTTP 认证失败等异常消息不泄露 access token。

---

## 三、文件边界与禁改区

- **允许修改**：
  - `Src/Core/Bocchi.Workspace/WorkspaceFormatVersion.cs`
  - `Src/Core/Bocchi.Workspace/BocchiDataInitializer.cs`
  - `Src/Core/Bocchi.Workspace/Content/Loaders/SiteSettingsLoader.cs`（仅限对齐非法 `formatVersion` 校验）
  - `Src/HomeServer/Bocchi.HomeServer/Services/SiteProfileSettingsService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/LocalizationSettingsService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/CategoryTreeService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/Git/ContentWorkspaceRemoteService.cs`
  - `Tests/Bocchi.Workspace.Tests/BocchiDataInitializerTests.cs`
  - `Tests/Bocchi.Workspace.Tests/WorkspaceFormatVersionTests.cs`（可新建）
  - `Tests/Bocchi.Workspace.Tests/LoaderTests.cs`（**仅当**需要补充 `SiteSettingsLoader` 非法 `formatVersion` 测试时可加，如担心与 T2 冲突优先放在 `WorkspaceFormatVersionTests.cs` 中直接测 `SiteSettingsLoader.Load`！）→ **严格约定：放在 `WorkspaceFormatVersionTests.cs`，不碰 `LoaderTests.cs`！**
  - `Tests/Bocchi.HomeServer.Tests/SiteProfileSettingsServiceTests.cs`
  - `Tests/Bocchi.HomeServer.Tests/LocalizationSettingsServiceTests.cs`
  - `Tests/Bocchi.HomeServer.Tests/CategoryTreeServiceTests.cs`
  - `Tests/Bocchi.HomeServer.Tests/ContentWorkspaceRemoteServiceTests.cs`
- **严格禁止修改**：
  - `Src/HomeServer/Bocchi.HomeServer/Build/BuildOrchestrator.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Services/HomeServerSetupService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Data/**`
  - `Src/Core/Bocchi.ContentModel/**`、`Src/Core/Bocchi.Generator/**`、`Src/Core/Bocchi.GeneratorContract/**`
  - `Src/Themes/**`、`Themes/**`、`Src/HomeServer/Bocchi.HomeServer/Components/**`
  - `Tests/Bocchi.Workspace.Tests/LoaderTests.cs`、`AGENTS.md`

---

## 四、测试要求（含真实负向断言）

1. **`WorkspaceFormatVersionTests.cs`（真实 YAML 解析与文件落盘校验）**：
   - 缺 `formatVersion` 字段或值为空时按 `1` 解释；
   - `formatVersion: "abc"`、`formatVersion: "2.0"`、`formatVersion: 0`、`formatVersion: -1`、`formatVersion: [1]` 全部被判定为非法（`TryReadFromYamlText` 返回 `false`、`EnsureExistingFileAllowsWrite` 抛异常、磁盘原文件字节完全未被修改、`SiteSettingsLoader.Load` 返回 `SITE_FORMAT_VERSION_INVALID` 错误）。
2. **`BocchiDataInitializerTests.cs`**：
   - 验证初始化生成的 `workspace/.gitignore` **不包含** `**/*.webp`，且保留 `**/*.thumb.*` / `**/*.preview.*`。
3. **运行时权威同步测试（`LocalizationSettingsServiceTests`、`CategoryTreeServiceTests`、`SiteProfileSettingsServiceTests`）**：
   - 先运行 `EnsureAsync` 初始化 DB；之后**在不重启、不重新调 `EnsureAsync` 的前提下直接改写磁盘 YAML**（`localization.yaml`、`categories.yaml`、`site.yaml`），立即调用 `GetBuildLocalizationOptionsAsync`、`GetBuildPostCategoriesAsync`、`GetBuildWorkCategoriesAsync`、`ReloadFromWorkspaceIfValidAsync`，断言返回与 DB 同步后的值**严格等于磁盘最新文件内容**；
   - 负向测试：磁盘写入损坏 YAML 或 `formatVersion: 99` 后调用上述方法必须抛出异常，不得静默返回旧 DB 投影，也不得覆盖磁盘文件。
4. **`ContentWorkspaceRemoteServiceTests.cs`（真实 Git 裸仓库端到端测试）**：
   - `ImportExistingAsync` 导入含 `formatVersion: 99` 的远端仓库时：必须抛异常、原本地 workspace 内容完整保留（已自动恢复）、`LastSyncStatus == "failed"`；
   - `ImportExistingAsync` 导入合法远端仓库时：导入前备份落在 `<data>/backups/workspace-import/...`（`state/` 下无备份文件夹），且 DB 中的 `SiteProfileSettings`/`LocalizationSettings`/`CategoryTrees` 与 `ContentItems` 已刷新为远端内容（不会残留本地旧站点的分类或语言）；
   - `PullFastForwardAsync` 拉取远端新文章后：自动刷新 `ContentItems` 与设置投影；若错误消息中模拟包含 access token，断言 `LastSyncMessage` 已脱敏。

---

## 五、自检命令与交付回执

```bash
dotnet build Bocchi.slnx -m:1 -nr:false
dotnet test --project Tests/Bocchi.Workspace.Tests/Bocchi.Workspace.Tests.csproj --no-build
dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build
```

交付回执需列明：新增/修改文件清单、新增与修改的测试用例清单、上述命令真实退出码与通过/失败统计。

---

## 六、实施决策与交接摘要

### 实施决策

- `formatVersion` 的缺省规则只适用于字段缺失或标量留空。写入防线、运行时站点设置和站点加载器共用正整数解析。加载器分别报告 `SITE_FORMAT_VERSION_INVALID` 与 `SITE_FORMAT_VERSION_UNSUPPORTED`。新建 Workspace 的忽略规则保留缩略图、预览图和缓存规则，原始 WebP 可入库。已有 Workspace 的用户忽略文件仍由用户维护。
- 构建入口从解析后的 YAML 直接返回本地化、Post 和 Work 分类设置，并同步 SQLite。各设置刷新入口串行做必要的规范化，内容相同时保留文件写入时间和投影 `UpdatedAt`。本地化同步直接更新当时磁盘上的 `site.yaml` 的 `language`，并从同一份 YAML 刷新 Site Profile，其余设置字段和自定义字段随文件保留。
- Git 导入把旧 Workspace 移入 `<data>/backups/workspace-import/<UTC 时间戳>-<唯一后缀>/`。导入先检查格式版本，再清理旧站点投影。远端缺分类时默认空树，缺本地化时从新站点的 `language` 初始化。拉取保留普通刷新对缺失文件的导出规则。Git 同步对两份 YAML 使用严格刷新入口，启动入口保留原来的坏文件日志行为。
- 拉取先记录完整 HEAD 并复制 Workspace 检查点，包括 `.git`、忽略文件和符号链接本身。这样回滚能恢复 Git 引用、工作树，以及可能被切换覆盖的忽略文件。代价是每次干净拉取需要一次完整目录复制，即使远端没有新提交，拉取时也需要额外磁盘空间。切换前失败且 HEAD 未变时保留当前工作树。若此时出现本地改动或 HEAD 无法确认，保留检查点供恢复。拉取成功后清理临时检查点。
- 真实扫描器通过独立 DbContext 逐批写入。同步前保存原设置与索引行，重扫前清理旧索引，确保被删除的远端内容也会从后台消失。同步失败时恢复原目录和原投影行（含文件与条目的主键），保留扫描历史供排查。凭据脱敏覆盖持久化状态、返回摘要以及传出的异常链。

### 文件和测试

| 层 | 新增及修改 |
| --- | --- |
| Workspace | `BocchiDataInitializer.cs`、`WorkspaceFormatVersion.cs`、`Content/Loaders/SiteSettingsLoader.cs` |
| Home Server | `Services/SiteProfileSettingsService.cs`、`Services/LocalizationSettingsService.cs`、`Services/CategoryTreeService.cs`、`Services/Git/ContentWorkspaceRemoteService.cs` |
| Workspace 测试 | 修改 `BocchiDataInitializerTests.Initialize_CreatesAllRequiredDirectoriesAndDefaultFiles`。新增 `WorkspaceFormatVersionTests`，覆盖缺省值、非法值、拒绝写入后的逐字节比对及加载器错误码。 |
| Home Server 设置测试 | `SiteProfileSettingsServiceTests` 新增运行时重载、等值重载和非法版本/坏 YAML。 `LocalizationSettingsServiceTests` 新增外部编辑、保留站点字段及等值刷新，扩充无效文件测试。 `CategoryTreeServiceTests` 新增 Post/Work 刷新、翻译名、稳定 ID 和等值刷新，扩充两个构建入口拒绝坏 YAML 和过新版本的断言。 |
| Git 端到端测试 | 新增 `ContentWorkspaceRemoteServiceTests` 的 12 个用例，使用真实 LibGit2 裸仓库及 SQLite。覆盖超前/非法版本、备份目录、缺少分类及本地化的新仓库、拉取新增及删除文章、扫描部分写入后失败并精确恢复原索引、拉取开始前出现的本地编辑以及外层和内层异常的凭据脱敏。 |

### 自检回执

| 命令 | 退出码 | 结果 |
| --- | ---: | --- |
| `dotnet build Bocchi.slnx -m:1 -nr:false` | 0 | 0 错误，519 条警告 |
| `dotnet test --project Tests/Bocchi.Workspace.Tests/Bocchi.Workspace.Tests.csproj --no-build` | 0 | 53 通过，0 失败，0 跳过 |
| `dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build` | 0 | 244 通过，0 失败，0 跳过 |
| `git diff --check` | 0 | 通过 |

共享树首次构建时曾遇到另一个构建进程占用 `Bocchi.HomeServer.deps.json`，重试通过。两条测试命令首次在默认沙箱内以 134 退出，原因是 MTP 无权限创建本地通信管道。允许本地管道后原命令重跑通过，表中是重跑结果。

执行方交付接口为 `SiteProfileSettingsService.ReloadFromWorkspaceIfValidAsync` 和 `CategoryTreeService.GetBuildWorkCategoriesAsync`。组合根及总签收由总控处理。
