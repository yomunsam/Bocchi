# T3：Workspace Git 提交引导与站点扩展设置

- **所属 Step**：`V1_S2_媒体派生管线与核心功能闭环`
- **推荐执行者**：**Astra / Sol**
- **迁移所有权**：**无**（禁止修改 `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **并行约束**：严禁修改 `Program.cs`、`MainLayout.razor`、`Localization/Dashboard/*.json`、`Settings/Index.razor` 的 **`SystemSection`**、`ContentEditor*`、`Friends.razor*`、`Users.razor*`、`Maintenance/**`、`Security/**`、`Src/Core/**`、`AGENTS.md`。

---

## 一、任务目标

打通日常工作流里最后两段半途断开的配置与版本操作：
1. 在 `Workspace.razor` 中补齐本地 **Git Commit 面板** 与 Push/Pull 前的未提交改动明确引导，不再让用户在 Dashboard 里改完文章却必须登服务器敲 `git commit`；
2. 在 `SiteProfileSettingsService.cs` 与 `/Admin/Settings/Profile`（即 `Settings/Index.razor` 的 `ProfileSection`）中补齐 `site.yaml` 已支持但后台此前无法配置的 **Author / Social / RSS·Sitemap·Search·FeedItemCount / Robots** 扩展字段。

---

## 二、详细需求

### 2.1 `Workspace.razor` Git Commit 与 Push/Pull 引导

1. **Git 提交面板**：
   - 当 `_gitStatus?.IsRepository == true` 时，在工作区侧栏（`Site check` / Git 状态区）清晰展示当前分支/提交与未提交变更数量（`DirtyFileCount`）；
   - 当 `DirtyFileCount > 0` 时展示提交表单：
     - Commit message 输入框（留空提交时可自动填充清晰默认值如 `"Update content"`，或使用按钮触发）；
     - 提交作者信息从 `SiteProfileSettingsService`（站点扩展设置 `Author.Name` / `Author.Email`，缺失时使用当前站点名/默认无害回退如 `bocchi@local`）构造 `ContentRepositoryAuthor`，调用 `IContentRepository.CommitAllAsync(...)`；
     - 提交完成后刷新 `_gitStatus` 与内容扫描结果，并显示简洁的状态提示。
2. **Push / Pull 前未提交改动引导**：
   - 现状：未提交任何修改时直接点 Push 只会推旧 HEAD；直接点 Pull 则在后台报错失败。
   - 改造：
     - 当 `_gitStatus?.DirtyFileCount > 0` 点击 Push 时：不直接静默推送旧提交，而是明确提示存在未提交改动，提供「提交并推送（Commit & Push）」一键完成路径或引导用户先填写提交说明完成 Commit；
     - 当 `_gitStatus?.DirtyFileCount > 0` 点击 Pull 时：明确提示存在本地未提交改动，需要先 Commit 后再拉取远端更新。
3. **UI 与 i18n 规则**：
   - 新增标签与提示必须使用 `@I18n["workspace.*"]`（不得硬编码新英文/中文展示文案）；已有页面中碰到的邻近新增区确保精简无冗余，遵守 `AGENTS.md`；
   - 在「§六、交付回执」列出全部新增 i18n Key 与 `zh-CN`/`en-US` 文案（**禁止修改 `Localization/Dashboard/*.json`**）。

### 2.2 `site.yaml` 扩展设置直读直写与后台表单（`SiteProfileSettingsService.cs` + `Settings/Index.razor`）

1. **服务层 `SiteProfileSettingsService.cs`**（**零数据库字段 / 零迁移**，直接以 `workspace/site/site.yaml` 为唯一事实源）：
   - 定义公开不可变/记录模型 `SiteExtendedSettings`：
     - `AuthorName`、`AuthorBio`、`AuthorEmail`、`AuthorAvatar`（`string?`）
     - `Social`（`IReadOnlyList<SocialLink>`）
     - `EnableRss`（`bool`，默认 `true`）
     - `EnableSitemap`（`bool`，默认 `true`）
     - `EnableSearch`（`bool`，默认 `true`）
     - `FeedItemCount`（`int`，默认 `20`）
     - `RobotsAllow`（`IReadOnlyList<string>`，默认 `["/"]`）
     - `RobotsDisallow`（`IReadOnlyList<string>`，默认 `[]`）
   - 新增方法：
     - `Task<SiteExtendedSettings> GetExtendedSettingsAsync(CancellationToken)`：在 `RefreshLock` 内读取 `site.yaml`（若不存在则按现有初始化逻辑先确保文件生成）并解析上述字段（字段映射与 `SiteSettingsLoader` 完全一致：`author.{name,bio,email,avatar}`、`social: [{platform, url}]`、`enableRss`、`enableSitemap`、`enableSearch`、`feedItemCount`、`robots.{allow,disallow}`）；
     - `Task SaveExtendedSettingsAsync(SiteExtendedSettings update, CancellationToken)`：
       - 在 `RefreshLock` 内执行 `WorkspaceFormatVersion.EnsureExistingFileAllowsWrite` 与 YAML 解析（遇到非法/过高 `formatVersion` 直接拒绝且不破坏磁盘文件）；
       - 严格校验输入：`FeedItemCount` 校验范围（例如 `>= 1` 且 `<= 200`，非法抛 `ArgumentOutOfRangeException` 或 `InvalidOperationException`）；`Social` 每项须包含非空 `Platform` 与合法 `http`/`https`/`mailto` URL；`AuthorAvatar` 非空时拒绝带控制字符/`javascript:` 协议的路径；
       - 就地更新 `YamlMappingNode` 上对应键（当 Author 全空时移除 `author` 节点以免写出无意义空映射；当 `RobotsAllow` 空列表时回退 `["/"]` 或按 `SiteSettingsLoader` 契约写入），**完整保留 `site.yaml` 中的基础字段、导航与一切未知键**；
       - 若与当前已有内容相同则幂等跳过无效磁盘写入。
2. **UI 层 `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Settings/Index.razor`（仅修改 `ProfileSection` 区域及对应 `@code`）**：
   - 在 `ProfileSection` 中以清晰分组面板（`bocchi-panel bocchi-settings-section`）展示并可保存上述扩展配置：
     - **作者资料与社交链接**：`Author.Name` / `Bio` / `Email` / `Avatar`；动态增删的社交链接行（Platform + Url + 删除图标按钮 + 添加按钮）；
     - **站点功能与 SEO**：`EnableRss`、`EnableSitemap`、`EnableSearch` 开关、`FeedItemCount` 数字输入、`Robots.Allow` / `Robots.Disallow` 每行一条路径前缀的多行输入；
   - 保存时与基本资料面板互不覆盖（独立保存动作，或清晰绑定到各自 SaveAsync）；
   - **严格隔离要求**：**严禁修改 `SystemSection` 分支**（该区域由合流阶段挂载 T4 的系统维护组件）；
   - **UI 与审美红线**：遵循 `AGENTS.md`——不写多余的副标题或字段说明长文，全部文本走 `@I18n["settings.profile.*"]` / `@I18n["settings.features.*"]`，在 §六回执提交对照表。

---

## 三、文件边界与禁改区

- **允许修改 / 新建**：
  - `Src/HomeServer/Bocchi.HomeServer/Services/SiteProfileSettingsService.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Workspace.razor*`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Settings/Index.razor*`（**仅限 `ProfileSection` 与 `@code` 新增成员，禁碰 `SystemSection`**）
  - `Tests/Bocchi.HomeServer.Tests/SiteProfileSettingsServiceTests.cs`
  - `Tests/Bocchi.HomeServer.Tests/WorkspaceGitCommitTests.cs`（新建）
- **严格禁止修改**：
  - `Src/HomeServer/Bocchi.HomeServer/Program.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Layout/MainLayout.razor`
  - `Src/HomeServer/Bocchi.HomeServer/Localization/Dashboard/*.json`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/Settings/Index.razor` 中的 `case SystemSection:` 分支
  - `Src/HomeServer/Bocchi.HomeServer/Services/{FriendLinksService,NoteCreationService,ThemeSettingsService,LocalizationSettingsService,CategoryTreeService}.cs`
  - `Src/HomeServer/Bocchi.HomeServer/Components/Pages/Admin/{Content/**,Site/**,Users.razor*}`
  - `Src/HomeServer/Bocchi.HomeServer/Maintenance/**`、`Src/HomeServer/Bocchi.HomeServer/Security/**`
  - `Src/Core/**`、`Src/Themes/**`、`Themes/**`、`AGENTS.md`

---

## 四、测试要求（含真实解析一致性与 Git 仓库实测）

1. **`SiteProfileSettingsServiceTests.cs`**：
   - 保存完整 `SiteExtendedSettings`（包含 Author、2 条 Social、关闭 RSS、修改 FeedItemCount=12、设置 RobotsAllow/Disallow），再同时用：
     - `GetExtendedSettingsAsync()` 读回校验字段完全一致；
     - `SiteSettingsLoader.Load(...)` 直接读取磁盘 `site.yaml` 校验 0 错误且与模型完全一致（验证写出的 YAML 与核心生成器 100% 互通）；
     - 同时存在未知自定义字段（如 `customFlag: true`）保存后仍保留；
   - 负向断言：非法 `Social.Url`（如 `ftp://bad` 或 `javascript:alert(1)`）与 `FeedItemCount <= 0` 被明确拒绝且不覆写 `site.yaml`；当 `site.yaml` 的 `formatVersion: 99` 时 `SaveExtendedSettingsAsync` 抛出异常且原文件字节不变。
2. **`WorkspaceGitCommitTests.cs`**：
   - 搭建真实本地 Git workspace，写入新内容使 `DirtyFileCount > 0`，触发 Workspace 组件/提交逻辑后验证：`DirtyFileCount == 0`、`HeadCommitSha` 前进、提交消息准确记录；空工作区无更改时不会产生空提交或异常。

---

## 五、自检命令

```bash
dotnet build Bocchi.slnx -m:1 -nr:false
dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build
```

---

## 六、交付回执

### 新增界面文案

| Key | zh-CN | en-US | ja-JP |
| --- | --- | --- | --- |
| workspace.git.noCommit | 暂无提交 | No commits yet | コミットなし |
| workspace.git.message | 提交说明 | Commit message | コミットメッセージ |
| workspace.git.commit | 提交更改 | Commit changes | 変更をコミット |
| workspace.git.clean | 没有待提交的更改 | No changes to commit | コミットする変更はありません |
| workspace.git.committed | 已提交更改 | Changes committed | 変更をコミットしました |
| workspace.git.commitFailed | 未能提交，请检查工作区和作者资料。 | Commit failed. Check the workspace and author details. | コミットできませんでした。作業ツリーと作者情報を確認してください。 |
| workspace.git.commitBeforePush | 请先提交工作区里的更改，再推送。 | Commit your changes before pushing. | プッシュする前に変更をコミットしてください。 |
| workspace.git.commitBeforePull | 请先提交工作区里的更改，再拉取。 | Commit your changes before pulling. | プルする前に変更をコミットしてください。 |
| workspace.git.checking | 正在检查 | Checking… | 確認中 |
| workspace.git.uninitialized | 尚未初始化 | Not initialized | 未初期化 |
| workspace.git.changedFormat | {0} 个文件待提交 | Changed files: {0} | 変更ファイル数：{0} |
| settings.profile.author | 作者资料 | Author profile | 作者プロフィール |
| settings.profile.authorName | 姓名 | Name | 名前 |
| settings.profile.authorEmail | 邮箱 | Email | メールアドレス |
| settings.profile.authorBio | 简介 | Bio | 自己紹介 |
| settings.profile.authorAvatar | 头像路径或网址 | Avatar path or URL | アバターのパスまたは URL |
| settings.profile.social | 社交链接 | Social links | ソーシャルリンク |
| settings.profile.platform | 平台 | Platform | サービス名 |
| settings.profile.linkUrl | 链接地址 | Link URL | リンク先 |
| settings.profile.removeLink | 删除链接 | Remove link | リンクを削除 |
| settings.profile.addLink | 添加链接 | Add link | リンクを追加 |
| settings.profile.saveExtended | 保存作者与站点功能 | Save author and site features | 作者とサイト機能を保存 |
| settings.profile.invalidExtended | 请检查头像、社交链接和订阅条目数。 | Check the avatar, social links, and feed item count. | アバター、ソーシャルリンク、配信件数を確認してください。 |
| settings.profile.invalidFile | 无法保存，请检查 site.yaml 的格式和版本。 | Cannot save. Check the format and version of site.yaml. | 保存できません。site.yaml の形式とバージョンを確認してください。 |
| settings.features.title | 站点功能与抓取规则 | Site features and crawler rules | サイト機能とクロール設定 |
| settings.features.rss | 启用 RSS 订阅 | Enable RSS | RSS を有効にする |
| settings.features.sitemap | 生成站点地图 | Generate sitemap | サイトマップを生成する |
| settings.features.search | 启用站内搜索 | Enable site search | サイト内検索を有効にする |
| settings.features.feedCount | 订阅条目数 | Feed item count | 配信件数 |
| settings.features.robotsAllow | 允许抓取的路径（每行一条） | Allowed paths (one per line) | クロールを許可するパス（1 行に 1 件） |
| settings.features.robotsDisallow | 禁止抓取的路径（每行一条） | Disallowed paths (one per line) | クロールを禁止するパス（1 行に 1 件） |
| workspace.check.title | 站点检查 | Site check | サイトチェック |
| workspace.check.last | 最近运行 | Latest check | 前回のチェック |
| workspace.check.none | 尚未检查 | No check yet | 未実行 |
| workspace.check.counts | 文件 / 内容项 | Files / items | ファイル / コンテンツ |
| workspace.check.errors | 错误 / 警告 | Errors / warnings | エラー / 警告 |
| workspace.git.init | 初始化 Git | Init Git | Git を初期化 |

### 实施与复验

- 基础资料和扩展设置分别保存。两种写入与语言同步共用同一把锁，每次在锁内读取最新 YAML。扩展设置保留作者、社交行和 robots 中的自定义键，等值保存跳过写盘，内容有变化时通过同目录临时文件替换。
- Git 面板显示分支、HEAD 与改动数。点击 Push 或 Pull 时重新读取工作树；存在未提交修改时提示先在本页面提交。提交使用站点作者、留空说明采用 `Update content`，完成后重新扫描并刷新状态。
- 修改 `Services/SiteProfileSettingsService.cs`、`Components/Pages/Admin/Workspace.razor`、`Components/Pages/Admin/Settings/Index.razor`，新增 `Settings/Index.razor.cs`。测试位于 `SiteProfileSettingsServiceTests.cs` 和新增的 `WorkspaceGitCommitTests.cs`。扩展设置用例覆盖基础资料并发保存、核心加载器读回、未知嵌套字段、幂等写盘和非法输入原字节保护；Git 用例覆盖真实提交、作者、消息、干净工作树及两种远程操作的过期状态保护。
- `dotnet build Bocchi.slnx -m:1 -nr:false` 退出 0。HomeServer 两个定向测试类 17/17 通过；`dotnet test --project Tests/Bocchi.HomeServer.Tests/Bocchi.HomeServer.Tests.csproj --no-build` 退出 0，293/293 通过，0 跳过。本回执记录分轨运行，整步最终结果以总控复验为准。
- Chrome 390 px 日文界面完成作者、社交行、订阅条目数编辑与保存；刷新读回成功，页面无横向溢出。随后在同一测试工作区提交真实改动，页面显示提交成功并回到干净状态。

### 合流接线

`Program.cs` 注册友链服务、受保护的头像预览及维护下载端点，`MainLayout.razor` 指向专用友链页并标记当前项，Settings 的 System 分支挂载维护卡。Dashboard 注册 `ja-JP`。三份语言资源共收录 S2 新键 95 条（T2 36、T3 37、T4 22）；中英各 1164 键且完全对等，日语 193 键覆盖全部 S2 新键、侧栏、常用操作和相关校验。其余旧键按现有英文回退读取。

Chrome 分别切换简中、英文、日文，实测友链导航当前项与空名称错误、账号改密不一致提示、维护下载按钮、作者表单、作品角色字段、工作区 Git 面板。未登录请求头像预览返回 HTTP 302。三份 JSON 均通过无重复键校验，交付表中全部三语文案与文件一致；`git diff --check` 退出 0。
