# V1_S2：媒体派生管线与核心功能闭环

**S2 四轨本地验收通过，可提交外部签收。** T2–T4 的既有外部签收记录为 `a5186bc`；T1 及 S2 整包待外部签收。

- **当前主干基线（T1 续工基线）**：`a5186bc`（已完成 T2–T4 与合流接线，`453295d` 之上的最新提交）
- **迁移所有权**：**无**（本 Step 全员**严禁修改** `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **参考路线图**：[V1_1.0版本路线图](../V1_1.0版本路线图.md)


### 四轨合流验收

Debug 与 Release 各完成五个项目 534/534 测试，0 失败、0 跳过。两次构建均成功，`Src/` 零警告，未报告许可证或 NuGet 警告。媒体专项 14/14、Web 专项 36/36，浏览器完成六组核验。HomeServer 已完成 Linux x64、Linux arm64、Windows x64、macOS arm64 的 Release 发布及原生库核对。平台运行边界与命令详见 [T1 回执](./T1_ImageSharp媒体派生管线与契约适配.md)。

### 2026-11-28 T2–T4 独立复验与签收（`a5186bc`）

- 独立全量构建成功：`dotnet build Bocchi.slnx -m:1 -nr:false` 0 错误、`Src/` 0 警告；全量测试 518/518 通过（0 失败、0 跳过），零数据库迁移。
- 中英文资源各 1164 键且完全对等，另已注册 `ja-JP` 并覆盖全部 95 个 S2 新键。T2–T4 及合流接线已于 `a5186bc` 独立提交落库。
- **架构拍板（方案 A）**：放弃存在 3.1.12 CVE / 3.2.x Release 编译期许可闸门冲突的 `SixLabors.ImageSharp`，**T1 统一切换至 `SkiaSharp` + `SkiaSharp.NativeAssets.Linux.NoDependencies`**（MIT/BSD，无许可闸门，适配 Ubuntu Noble glibc 运行镜像）。T1 已在 `a5186bc` 上完成，暂存补丁已清理。
- 分轨证据见 [T2 友链与编辑](./T2_友链管理页与内容编辑闭环.md)、[T3 工作区与站点设置](./T3_WorkspaceGit提交引导与站点扩展设置.md)、[T4 账号与备份](./T4_账号安全闭环与后台备份导出.md)。

---

## 一、Step 目标

按「跨主题高并发 + 严格写集互斥」一次打通 `V1` 剩余最关键的架构与产品闭环：
1. **SkiaSharp 媒体派生管线**（`T1`）：在不污染 `workspace/` 的前提下，于 `<data>/cache/derivatives/` 生成 WebP 多档位响应式派生图与尺寸元数据，进入 `Theme Contract v1` 与 `bocchi-mono` 模板；
2. **友链管理与内容编辑闭环**（`T2`）：补齐独立友链管理页（`friends.yaml` CRUD）、Work 专属元数据表单（含分类）、Post 封面字段、Note 按站点时区建目录与防误改 `id`；
3. **Workspace Git 提交引导与站点扩展设置**（`T3`）：补齐 Dashboard 内的 Git Commit / Push·Pull 未提交引导，以及基于 `site.yaml` 直读直写的 Author / Social / RSS·Sitemap·Search·FeedItemCount / Robots 完整配置；
4. **账号安全闭环与后台维护导出**（`T4`）：补齐外部登录显式绑定、个人改密与管理员重置密码、CLI 离线应急重置管理员密码，以及管理员后台全量备份下载与纯 Workspace 导出（不含 `.git/`）。

---

## 二、并行轨道、模型分工与文件所有权

本 Step 包含 **4 条严格文件互斥的并行轨道**，可同时派发给 4 个 Codex 会话并行实施：

| 任务书 | 建议执行者 | 核心产出 | 允许修改/新建的文件边界（严格互斥） |
| --- | --- | --- | --- |
| [`T1_ImageSharp媒体派生管线与契约适配.md`](./T1_ImageSharp媒体派生管线与契约适配.md) | **Sol** | 引入 `SkiaSharp` + `SkiaSharp.NativeAssets.Linux.NoDependencies`；复用已有草稿并切换图像后端；新增 `Media/` 派生处理器与 `cache/derivatives/` 磁盘缓存、`ProcessMediaStage`、`CopyMediaStage` 多档位产出、正文 `<picture>` + `width`/`height` + `AtomFeedGenerator` 绝对链接适配、指纹管线版本失效、`MediaReferenceInput` 增量扩展与 `bocchi-mono` (`0.5.0`) 适配 | `Directory.Packages.props`<br>`Src/Core/Bocchi.Generator/Bocchi.Generator.csproj`<br>`Src/Core/Bocchi.Generator/GeneratorServiceCollectionExtensions.cs`<br>`Src/Core/Bocchi.Generator/ContentGraph/{MediaAsset,MediaPathRewriter,ContentGraphBuilder,GraphPost,GraphTypes}.cs`<br>`Src/Core/Bocchi.Generator/Media/**`<br>`Src/Core/Bocchi.Generator/Pipeline/{GeneratorPipeline,Stages/ProcessMediaStage,Stages/CopyMediaStage,Stages/ComputeFingerprintStage}.cs`<br>`Src/Core/Bocchi.Generator/SiteArtifacts/AtomFeedGenerator.cs`<br>`Src/Core/Bocchi.Generator/ThemeInputs/**`<br>`Src/Themes/Bocchi.Theme.FluidStatic/**`<br>`Src/Themes/Bocchi.Themes.BuiltIn.Bundle/**`<br>`Themes/bocchi-mono/**`<br>`Tests/Bocchi.Generator.Tests/**` |
| [`T2_友链管理页与内容编辑闭环.md`](./T2_友链管理页与内容编辑闭环.md) | **Astra** | `FriendLinksService`（`friends.yaml` CRUD + 头像上传 `friends/assets/` + `formatVersion` 防线）；`/Admin/Site/Friends` 友链管理页；`ContentEditor` Work 专属元数据表单（含 Work 分类与未知 YAML 保留）、Post 封面字段、Note 按站点时区建目录与禁改 `id` | `Src/HomeServer/Bocchi.HomeServer/Services/{FriendLinksService,NoteCreationService}.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Site/Friends.razor*`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Content/ContentEditor*`<br>`Tests/Bocchi.HomeServer.Tests/{FriendLinksServiceTests,NoteCreationServiceTests,ContentEditorMetadataTests}.cs` |
| [`T3_WorkspaceGit提交引导与站点扩展设置.md`](./T3_WorkspaceGit提交引导与站点扩展设置.md) | **Astra / Sol** | `Workspace.razor` Git Commit 面板与 Push/Pull 前脏工作区引导；`SiteProfileSettingsService` 新增基于 `site.yaml` 直读直写的 `SiteExtendedSettings`；`Settings/Index.razor`（不含 `SystemSection`）暴露 Author / Social / RSS·Sitemap·Search·FeedCount / Robots 设置 | `Src/HomeServer/Bocchi.HomeServer/Services/SiteProfileSettingsService.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Workspace.razor*`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Settings/Index.razor*`<br>`Tests/Bocchi.HomeServer.Tests/{SiteProfileSettingsServiceTests,WorkspaceGitCommitTests}.cs` |
| [`T4_账号安全闭环与后台备份导出.md`](./T4_账号安全闭环与后台备份导出.md) | **Sol + Astra** | `AccountEndpoints` 外部登录显式绑定（防跨账号劫持）；`Users.razor` 绑定入口、改密与管理员重置密码（清除锁定）；`MaintenanceCli` 新增 `reset-admin-password`（受 `DataRootLock` 保护）；`DataBackupService`/`WorkspaceExportService` 纯 Workspace 导出（不含 `.git/`）；`MaintenanceEndpoints` + `BocchiSystemMaintenanceCard.razor` 后台触发备份与导出 | `Src/HomeServer/Bocchi.HomeServer/Security/AccountEndpoints.cs`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Users.razor*`<br>`Src/HomeServer/Bocchi.HomeServer/Maintenance/**`<br>`Src/HomeServer/Bocchi.HomeServer/Components/Ui/BocchiSystemMaintenanceCard.razor*`<br>`Tests/Bocchi.HomeServer.Tests/{AccountSecurityTests,MaintenanceEndpointsTests,MaintenanceCliTests}.cs` |

> **关键协同与隔离规则**：
> 1. **公共组合根隔离（T1–T4 严格禁改）**：
>    - `Src/HomeServer/Bocchi.HomeServer/Program.cs`
>    - `Src/HomeServer/Bocchi.HomeServer/Components/Layout/MainLayout.razor`
>    - `Src/HomeServer/Bocchi.HomeServer/Localization/Dashboard/{zh-CN,en-US}.json`
>    - `Src/HomeServer/Bocchi.HomeServer/Data/BocchiDbContext.cs`、`Src/HomeServer/Bocchi.HomeServer/Data/Migrations/**`、`AGENTS.md`
> 2. **i18n JSON 防冲突规范（重要）**：
>    - T2、T3、T4 在 UI 中**必须全部使用 `I18n["..."]` 键名**（不得直接写死英文或中文展示文本）。由于 `DashboardLocalizationService` 在资源键缺失时会安全回退返回 key 本身，各轨道可在不修改 `Localization/Dashboard/{zh-CN,en-US}.json` 的前提下独立编译和通过单测；
>    - 每条涉及 UI 的轨道（T2、T3、T4）必须在各自任务书「§六、交付回执」中**按键值表格列出全部新增 i18n Key 及 `zh-CN` / `en-US` 推荐文案**，由合流阶段统一合并进 JSON 并核验中英文键集合完全一致。
> 3. **Settings `SystemSection` 隔离**：
>    - T3 仅编辑 `Settings/Index.razor` 的 `ProfileSection` 及相关表单逻辑，**严禁修改 `SystemSection`**；T4 将后台维护 UI 封装为独立组件 `Components/Ui/BocchiSystemMaintenanceCard.razor`，在合流接线阶段挂入 `SystemSection`。
> 4. **禁止阅读 `**/Vibe/`**：全员严禁读取或引用各处 `Vibe/` 目录。

---

## 三、合流接线清单（Integration Wiring — 4 轨完成后由总控/协调线程执行）

1. **`Src/HomeServer/Bocchi.HomeServer/Program.cs`**：
   - 注册 T2 新增的 `FriendLinksService`（Scoped）；若 T4 将纯 Workspace 导出拆为独立服务则同步注册；
   - 在路由映射区接入 T4 新增的 `app.MapBocchiMaintenanceEndpoints()`；
   - 核对 `MaintenanceCli.IsMaintenanceCommand(args)` 能够在建库/迁移前处理 `reset-admin-password`。
2. **`Src/HomeServer/Bocchi.HomeServer/Components/Layout/MainLayout.razor`**：
   - 将侧边栏「Friends」导航链接从 `/Admin/Content?kind=FriendLink` 更新为 `/Admin/Site/Friends`，并更新 `IsFriendLinksActive()` 匹配 `/Admin/Site/Friends`。
3. **`Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Settings/Index.razor`**：
   - 在 `SystemSection` 内挂载 T4 新增的 `<BocchiSystemMaintenanceCard />`。
4. **`Src/HomeServer/Bocchi.HomeServer/Localization/Dashboard/{zh-CN,en-US}.json`**：
   - 合并 T2、T3、T4 交付回执中声明的全部新增 i18n key，核验两份 JSON 文件键集合 100% 对等、JSON 合法、文案简练自然（符合 `AGENTS.md` 去冗余解释原则）。
5. **全量本机验收**（遵循 MTP 参数规则）：
   ```bash
   dotnet build Bocchi.slnx -m:1 -nr:false
   dotnet test --solution Bocchi.slnx --no-build
   ```

---

## 四、Step 总验收标准

1. **全量构建与测试全绿**：`dotnet build Bocchi.slnx -m:1 -nr:false` 与 **`dotnet build Bocchi.slnx -c Release -m:1 -nr:false`** 均需 0 错误、0 许可警告、`Src/` 0 警告；`dotnet test --solution Bocchi.slnx --no-build` 全部通过、0 失败、0 跳过；零 EF Core 迁移。
2. **T1 媒体派生（`SkiaSharp`）**：
   - 依赖为 `SkiaSharp` + `SkiaSharp.NativeAssets.Linux.NoDependencies`（无 `SixLabors.ImageSharp` 依赖，无编译期许可闸门）；`cache/derivatives/{sha256}/` 生成多档 WebP 与版本化 `meta.json`，二次构建命中缓存，**`workspace/` 全程零新增派生文件**；
   - 不放大原图（仅生成严格小于原宽的档位），EXIF 方向自动归一化且隐私 EXIF 已剥离，动图/SVG/损坏图片安全降级不中断构建；
   - `posts.json`/`works.json`/正文 `<picture>`/`width`/`height` 与 `bocchi-mono` `0.5.0` 产出正确，且 `feed.xml` 无相对媒体残留路径；`Deferred/` 临时草稿补丁已在合流后清理。
3. **T2 友链与编辑闭环**：
   - `/Admin/Site/Friends` 可完成友链增删改、排序、状态切换与头像上传并持久化到 `workspace/friends/friends.yaml`；
   - Work 编辑器可编辑 `category`（存稳定 slug、兼容旧 name）、`role`/`period`/`cover`/`stack`/`links`/`featured` 且不丢未知 YAML 键；Post 支持封面；Note 按站点时区落目录且禁止改写 `id`。
4. **T3 Git 提交与站点设置**：
   - `Workspace.razor` 可直接填 commit message 提交本地变更并在 Push/Pull 前清晰引导未提交更改；
   - `/Admin/Settings/Profile` 可编辑保存 Author / Social / RSS / Sitemap / Search / FeedItemCount / Robots 到 `site.yaml` 且不丢未知字段、受 `formatVersion` 防线保护。
5. **T4 账号安全与维护导出**：
   - 已登录管理员可通过 `/Account/ExternalLogin/Link` 显式绑定外部账号并拒绝绑定已被其他用户占用的凭据；
   - 后台支持本人改密、管理员重置密码（清锁定），CLI `reset-admin-password` 受 `DataRootLock` 保护且不向终端打印明文密码；
   - 管理员可下载完整备份 zip 与纯 Workspace zip（仅包含 `workspace/` 内容且排除 `.git/`），未授权请求一律拦截。
