# T1：媒体派生管线与契约适配（SkiaSharp）

> **本机验收已通过，待外部签收。** 在 T2–T4 已签收的基线 `a5186bc` 上完成 SkiaSharp 媒体派生。Debug 和 Release 的全量结果与平台核验见第六节。

- **所属 Step**：`V1_S2_媒体派生管线与核心功能闭环`
- **推荐执行者**：**Sol**
- **迁移所有权**：**无**（禁止修改 `BocchiDbContext.cs` 或生成 EF Core 迁移）
- **并行约束**：严禁修改 `Src/HomeServer/Bocchi.HomeServer/**`、`Src/Core/Bocchi.ContentModel/**`、`Src/Core/Bocchi.Workspace/**`、`AGENTS.md`（T2–T4 已落库在 `a5186bc`）。

---

## 一、任务目标

基于宽松开源跨平台方案 **`SkiaSharp`**（`MIT / BSD`，无许可密钥、配合 `SkiaSharp.NativeAssets.Linux.NoDependencies` 直接覆盖 Ubuntu 24.04 Noble `aspnet:10.0` x64/arm64 与 macOS/Windows），建立完整的 v1.0 媒体派生流水线与向前兼容的 Theme Contract 契约：
1. 在 `<data>/cache/derivatives/{sha256}/` 生成并缓存响应式 WebP 派生图与宽高元数据，保证 `workspace/` 与 Git 仓库绝不被派生文件污染；
2. 将实测宽高与 WebP 响应式变体接入正文渲染（`<picture>` + `<source type="image/webp">` + `width`/`height`/`loading="lazy"`/`decoding="async"`）及 `Theme Contract v1` 增量输入模型；
3. 确保 `AtomFeedGenerator.cs` 在外置阅读器中绝不因 `<picture>`/`<source srcset="/media/...">` 出现失效的相对路径；
4. 同步升级 `Themes/bocchi-mono/` 至 `0.5.0` 消费响应式封面与头像派生图，并确保 **`Debug` 与 `Release` 构建全绿、零许可警告**。

---

## 二、详细需求

### 2.0 既有草稿

从 `a5186bc` 恢复媒体后端与主题草稿后，将图像解码及 WebP 编码切换至 SkiaSharp。两份暂存补丁已在双配置全量验收通过后移除。

### 2.1 引入 `SkiaSharp`（中央包管理）

1. **`Directory.Packages.props`**：移除 `SixLabors.ImageSharp`，登记 **`SkiaSharp`** 与 **`SkiaSharp.NativeAssets.Linux.NoDependencies`**（选用最新稳定 `3.119.x` 无已知 CVE 版本，例如 `3.119.0` 或更高 `3.119.*`，确保 `dotnet build` / NuGet Audit 零安全告警且同时支持 Linux glibc x64/arm64 容器与 macOS/Windows）。
2. **`Src/Core/Bocchi.Generator/Bocchi.Generator.csproj`**：引用 `<PackageReference Include="SkiaSharp" />` 与 `<PackageReference Include="SkiaSharp.NativeAssets.Linux.NoDependencies" />`（让使用 `Bocchi.Generator` 的 `Bocchi.HomeServer` 发布镜像自动带上自包含 `libSkiaSharp.so`）。
3. 严禁把任何派生图片包依赖反向引入 `Bocchi.ContentModel` 或 `Bocchi.Workspace`。

### 2.2 `MediaAsset` 与派生处理器 / 磁盘缓存（`Src/Core/Bocchi.Generator/Media/` & `ContentGraph/MediaAsset.cs`）

1. **扩展 `MediaAsset.cs`**（增量只加字段，保持既有属性兼容）：
   - `public int? Width { get; init; }`
   - `public int? Height { get; init; }`
   - `public IReadOnlyList<MediaVariant> Variants { get; init; } = [];`
   - 新增 `MediaVariant` record（至少包含 `Path`（站点根相对路径，如 `/media/_derived/{sha16}/w480.webp`）、`CacheAbsolutePath`（internal 或供 `CopyMediaStage` 读取写入 Sink）、`Format`（如 `"webp"`）、`Width`、`Height`、`Sha256`、`SizeBytes`、`ContentType`（`"image/webp"`））。
2. **`Src/Core/Bocchi.Generator/Media/MediaDerivativeProcessor.cs`**（基于 `SkiaSharp` 重写解码、旋转、缩放与 WebP 编码）：
   - **目标输出档位与不可变 URL 约定**：
     - 响应式宽度目标：`[480, 960, 1600]`；
     - 严格**禁止放大（No Upscaling）**：仅生成严格小于原图规范化宽度 `originalWidth` 的档位；
     - 对于静态 `.jpg` / `.jpeg` / `.png`，若尚未有同宽 WebP 变体，额外生成一张**原尺寸 `w{originalWidth}.webp`** 作为最大宽度 WebP（如果原图本身已经是单帧 `.webp`，不再额外重压一张同尺寸重复 WebP，仅生成更小响应式档位即可）；
     - 每个变体的站点路径统一为：`/media/_derived/{sha16}/w{targetWidth}.webp`（其中 `sha16` 为源文件 `MediaAsset.Sha256[..16]`）；
     - 每个变体的磁盘缓存路径统一在 `BocchiDataLayout.DerivativesDirectory` 下：`{sha256}/w{targetWidth}.webp`，配一份 `{sha256}/meta.json`（包含 `PipelineVersion`、`OriginalWidth`、`OriginalHeight`、`Variants` 清单）。
   - **SkiaSharp 处理规则**：
     - 读取前检查扩展名：仅对 `.jpg`、`.jpeg`、`.png`、`.webp` 尝试使用 `SKCodec.Create` 解码；`.svg`、`.gif`、`.avif` 及非图片文件直接透传，不做重编码（保持 `Variants = []`）；
     - **EXIF 方向与动图判定（必检）**：
       - 用 `using var codec = SKCodec.Create(...)` 读取 `codec.FrameCount` 与 `codec.EncodedOrigin`；
       - 解码为 `SKBitmap` 后，按 `codec.EncodedOrigin` 完整处理所有 8 种 `SKEncodedOrigin` 旋转/翻转（例如使用 `SKCanvas` 坐标矩阵变换写入正确宽高的定向 `SKBitmap`，再计算规范化后的 `originalWidth` / `originalHeight`），确保竖拍照片宽高与方向完全正确；
       - 若 `codec.FrameCount > 1`（例如动图 WebP）：仅保留归一化后的宽高（若可读取）并**跳过 WebP 重编码**（`Variants = []`），保证动图不被破坏为静态图；
     - **缩放与 WebP 编码**：
       - 使用高质量重采样（如 `SKSamplingOptions(SKCubicResampler.Mitchell)` 或等价高质量缩放）缩放到目标 `(targetWidth, targetHeight)`，再调用 `SKImage.FromBitmap(...)` / `Encode(SKEncodedImageFormat.Webp, quality)`（建议 quality ~82）写出；
       - 由解码后的像素 `SKBitmap` 重新编码输出 WebP，天然不包含原图的 EXIF/GPS/XMP 隐私元数据；
     - 使用无锁/并发安全的临时文件写入再 `File.Move(..., overwrite: true)` 更新缓存文件与 `meta.json`（补丁中的 `MediaDerivativeCache` 已有良好实现，继续复用或检查其并发安全）；
     - **缓存命中**：若 `{sha256}/meta.json` 存在、`PipelineVersion` 一致且列出的全部缓存文件均存在且非空，直接复用缓存结果，不重复解码编码；
     - **损坏图片优雅降级**：若 `SKCodec.Create` 返回 `null`、`Decode` 返回非 `SKCodecResult.Success` / 空位图或发生 I/O 异常，记录 `BuildLogLevel.Warning`，**降级保留原始 `MediaAsset`（`Width = null, Height = null, Variants = []`），不得导致整次构建崩盘**。
3. **注册服务**：在 `Src/Core/Bocchi.Generator/GeneratorServiceCollectionExtensions.cs` 注册 `MediaDerivativeProcessor` 及新 Stage `ProcessMediaStage`。

### 2.3 流水线衔接、正文 `<picture>` 增强、指纹与 Feed 适配

1. **`ProcessMediaStage.cs` & `GeneratorPipeline.cs`**：
   - 在 `GeneratorPipeline.cs` 中将 `ProcessMediaStage` 插入 `_graph`（`BuildContentGraphStage`）之后、`_writeInput`（`WriteThemeInputStage`）之前；
   - `ProcessMediaStage` 对 `session.Graph.MediaAssets` 执行派生，生成带有 `Width`、`Height`、`Variants` 的新版 `MediaAsset` 清单；
   - 用处理后的资产信息丰富：
     - `GraphPost` / `GraphPage` / `GraphWork` / `GraphNote` / `GraphFriend` 的 `Cover` / `Avatar` / `Media`；
     - 正文 `BodyHtml` 中的本地图片引用：新建/使用通用 HTML 图片增强器（严格按 `<img ...>` token 解析匹配 `src="/media/..."`）：
       - 自动补充 `width`、`height`（若已有则不覆盖或规范对齐）、`loading="lazy"`、`decoding="async"`（仅在原标签未显式指定时补充）；
       - 若该媒体存在 WebP variants，将 `<img ...>` 包装为：
         ```html
         <picture><source type="image/webp" srcset="/media/_derived/.../w480.webp 480w, ..." sizes="(max-width: 760px) 100vw, 720px"><img src="/media/..." ...></picture>
         ```
         （注意防重复包装，避免已被 `<picture>` 包裹的图片再次套娃）；
   - 将更新后的 `ContentGraph` 写回 `session.Graph`。
2. **`CopyMediaStage.cs`**：
   - 除了复制每项原始 `MediaAsset`，遍历每个 `asset.Variants` 一并作为 `ArtifactKind.Media` 写入 `IBuildSink`（按 `variant.Path` 去重，确保同一共享文件只输出一次）。
3. **`ComputeFingerprintStage.cs`**：
   - 纳入派生管线版本常数（例如 `mediaDerivativePipeline=v1`），保证后续调优派生宽度/质量或升版时能自动击穿旧构建短路缓存；同时将 `asset.Variants` 的 `Path` 与 `Sha256` 纳入媒体指纹循环。
4. **`AtomFeedGenerator.cs`**：
   - 审核并升级 `AbsolutizeHtmlLinks`（或增加 Atom 专用链接绝对化逻辑）：现在正文中包含 `<source type="image/webp" srcset="/media/_derived/... 480w, /media/_derived/... 960w">` 等多 URL 属性；
   - 要求：`feed.xml` 的 `<content type="html">` 中**绝不能残留任何站内根相对 URL**（无论 `src`、`href` 还是 `<source srcset="...">` 都应转为 `BaseUrl` 绝对路径，或者在 Feed 输出副本中解包 `<picture>` 只保留绝对化后的 `<img src="https://...">` 供各 RSS 阅读器稳定兼容；注意只作用于 Atom 输出，不得修改 `GraphPost.BodyHtml`）。

### 2.4 Theme Contract v1 增量扩展与 `bocchi-mono` 适配

1. **`InputModels.cs` & `ThemeInputWriter.cs`**：
   - `MediaReferenceInput` 保持既有位置构造参数兼容，以增量可选属性扩展：
     ```csharp
     public sealed record MediaReferenceInput(string Path, string? Alt = null)
     {
         public int? Width { get; init; }
         public int? Height { get; init; }
         public IReadOnlyList<MediaVariantInput>? Variants { get; init; }
     }
     ```
     新增 `MediaVariantInput`（`Path`、`Format`、`Width`、`Height`）；
   - `ThemeInputWriter` 建立 `assetsBySitePath` 索引，在映射 `Cover`、`Avatar` 与 `Media` 时填入对应的 `Width`、`Height`、`Variants`；无派生时相关字段可为 `null` 或空列表，对不关心派生的第三方主题完全向后兼容。
2. **`Src/Themes/Bocchi.Theme.FluidStatic/FluidStaticRenderer.ContentMapping.cs`**：
   - 在 `MapMediaReference`（或封面/头像映射字典）中以**通用契约方式**透传：
     - `width`、`height`、`hasDimensions`
     - `variants`、`hasWebpVariants`、`webpSrcset`（由 `webp` 变体拼接的 `"{path} {width}w"` 逗号列表，空时为 `""`）
   - 不包含任何 `bocchi-mono` 专有硬编码。
3. **`Themes/bocchi-mono/` 与 `DefaultThemeBundle.cs`**：
   - 更新 `Themes/bocchi-mono/templates/pages/article.liquid`、`works.liquid`、`friends.liquid` 等消费封面/头像的模板：
     - 当 `hasWebpVariants` 为真时输出 `<picture><source type="image/webp" srcset="{{ ...webpSrcset }}" ...><img ...></picture>`；
     - 存在 `width`/`height` 时输出对应尺寸属性，并补上 `loading="lazy"`（或列表/头像懒加载）与 `decoding="async"`；
   - 将 `Themes/bocchi-mono/theme.json` `"version"` 与 `Src/Themes/Bocchi.Themes.BuiltIn.Bundle/DefaultThemeBundle.cs` `ThemeVersion` 递增至 `"0.5.0"`。

---

## 三、文件边界与禁改区

- **允许修改 / 新建**：
  - `Directory.Packages.props`
  - `Src/Core/Bocchi.Generator/Bocchi.Generator.csproj`
  - `Src/Core/Bocchi.Generator/GeneratorServiceCollectionExtensions.cs`
  - `Src/Core/Bocchi.Generator/ContentGraph/{MediaAsset,MediaPathRewriter,ContentGraphBuilder,GraphPost,GraphTypes}.cs`
  - `Src/Core/Bocchi.Generator/Media/**`（新建）
  - `Src/Core/Bocchi.Generator/Pipeline/{GeneratorPipeline,Stages/ProcessMediaStage,Stages/CopyMediaStage,Stages/ComputeFingerprintStage}.cs`
  - `Src/Core/Bocchi.Generator/SiteArtifacts/AtomFeedGenerator.cs`
  - `Src/Core/Bocchi.Generator/ThemeInputs/**`
  - `Src/Themes/Bocchi.Theme.FluidStatic/**`
  - `Src/Themes/Bocchi.Themes.BuiltIn.Bundle/**`
  - `Themes/bocchi-mono/**`
  - `Tests/Bocchi.Generator.Tests/**`
- **严格禁止修改**：
  - `Src/HomeServer/**`、`Src/Core/Bocchi.ContentModel/**`、`Src/Core/Bocchi.Workspace/**`、`Src/Core/Bocchi.GeneratorContract/**`
  - `Tests/Bocchi.HomeServer.Tests/**`、`AGENTS.md`

---

## 四、测试要求（含真实图片生成与负向降级测试）

在 `Tests/Bocchi.Generator.Tests/` 中用 `SkiaSharp` 现场生成真实字节流图片（**不引入静态二进制大图片**）编写以下测试：

1. **`MediaDerivativeTests.cs`（新建）**：
   - 生成一张 **600x400 JPEG** 和一张 **2000x1000 PNG**，执行派生与完整构建：
     - 600px 图片仅生成 `w480.webp` 与 `w600.webp`（**严禁放大生成 `w960.webp` / `w1600.webp`**）；
     - 2000px 图片生成 `w480.webp`、`w960.webp`、`w1600.webp`、`w2000.webp`；
     - 检查输出文件确实是合法 WebP（通过 `SKCodec.Create` 确认 `EncodedFormat == SKEncodedImageFormat.Webp`），且不包含 EXIF/Orientation 残留元数据（`EncodedOrigin == SKEncodedOrigin.TopLeft`）；
     - 检查派生文件写入 `<data>/cache/derivatives/{sha256}/` 与 `output/public/media/_derived/{sha16}/`，**且 `workspace/` 目录下零新增文件**；
   - **缓存命中验证**：记录派生目录文件的 `LastWriteTimeUtc` 后执行二次构建（或强制重建），确认已存在派生图被直接复用未被重新编码重写；
   - **EXIF Orientation 验证**：构造带 EXIF Orientation 旋转标签（例如 800x600 JPEG 注入 EXIF APP1 Orientation=6 / 90° CW，可用最小合法 JPEG APP1 段构造）的真实图片，验证 `MediaAsset` 与输出派生图均得到旋转后的正确宽高（600x800）；
   - **动图 / SVG 与损坏图片负向降级验证**：工作区同时包含合法 `.svg` 与内容为乱码字节的 `broken.jpg` 时，完整构建必须成功不抛异常，且日志包含针对 `broken.jpg` 的 Warning，前端依然保留原图路径 fallback。
2. **全链路契约与 SEO 回归**：
   - 验证 `posts.json` / `works.json` 中 `cover` 与 `media` 携带 `width` / `height` / `variants`；
   - 验证 `bocchi-mono` 生成的文章详情页、作品卡片和友链页面 HTML 实际包含 `<picture>`、`<source type="image/webp" srcset="...">` 与 `width`/`height`；
   - 验证 `feed.xml` 对含 `<picture>` 的文章输出时，所有 `<img src>` 与 `<source srcset>`（若保留）均不含未解析的站点相对路径 `/media/...`。

---

## 五、自检命令（含 Release 无许可阻塞验证）

```bash
dotnet build Bocchi.slnx -m:1 -nr:false
dotnet build Bocchi.slnx -c Release -m:1 -nr:false
dotnet test --solution Bocchi.slnx --no-build
dotnet test --solution Bocchi.slnx -c Release --no-build
```

---

## 六、交付回执

### 2026-11-28 历史记录（ImageSharp 选型排查与补丁封存）

**以下为封存草稿时的排查背景**；已于 `a5186bc` 之后正式拍板改用 **`SkiaSharp`** 续工。

- 官方 NuGet 的最新 `3.1.x` 为 `3.1.12`，列有高危公告。为了满足安全要求，草稿选用同主版本的 `3.2.1`。官方包在当前环境可完成还原，Debug 会给出许可证警告，Release 则要求有效的构建许可证。后续选用 SkiaSharp。[NuGet 3.1.12](https://www.nuget.org/packages/SixLabors.ImageSharp/3.1.12)、[NuGet 3.2.1](https://www.nuget.org/packages/SixLabors.ImageSharp/3.2.1)、[Six Labors 许可说明](https://docs-v3.sixlabors.com/articles/imagesharp/index.html)
- 媒体后台草稿 包含 15 个文件。依赖集中在 `Directory.Packages.props` 与 Generator 项目，草稿保存了派生处理器、原子写入的版本化缓存、图和流水线接线、CopyMediaStage 去重、指纹、Theme Contract JSON、Atom URL 绝对化，以及 `GeneratorSeoOutputTests.Atom_UsesStableLanguageSpecificIdsAndAbsoluteBodyUrls` 对多条 `srcset` 候选和 data URI 的断言。
- 主题与 HTML 草稿 包含 15 个互斥路径，保存 HTML 增强器、通用 HTML URL 重写、FluidStatic 契约映射、主题模板和专项测试。两个补丁以 `453295d` 为共同基线，**并已验证可在 `a5186bc` 上无冲突应用**。
- 接线约定为 `Bocchi.Generator.Media.MediaHtmlEnhancer.Enhance(string html, IReadOnlyDictionary<string, MediaAsset> assetsBySitePath)`。Generator 在 Post、Page、Work、Note 的正文上调用，以 `MediaAsset.SiteRelativePath` 为资产表键，WebP 变体的站点路径为 `MediaVariant.Path`。Atom 复用 `Bocchi.MediaMarkup.HtmlMediaMarkup.RewriteUrls`。

### 历史实测（ImageSharp 探针）

| 验证 | 退出码 | 结果 |
| --- | ---: | --- |
| 从官方 NuGet 还原 `net10.0` 的 `3.2.1` 独立探针 | 0 | 已还原真实包，NuGet 审计未报告漏洞 |
| 探针 Debug 构建 | 0 | 0 错误，1 条许可证警告 |
| 探针 Release 构建 | 1 | 缺少有效的 Six Labors 构建许可证，1 个错误 |
| 对隔离基线执行 `git apply --check` 和 `git apply` | 0 | 后台补丁恢复的 15 个文件逐字节一致。两补丁合用可恢复全部 30 个路径，文件集无交集。 |
| 共享构建退出检查和 `git diff --check` | 0 | 15 个后台路径与基线逐字节一致 |

### 最终实现与验收

- Generator 实现覆盖 `Directory.Packages.props`、`Bocchi.Generator.csproj`、`GeneratorServiceCollectionExtensions.cs`、ContentGraph 下的 `ContentGraphBuilder.cs` 和 `MediaAsset.cs`，以及 Media 下的 `MediaDerivativeProcessor.cs`、`MediaDerivativeCache.cs`、`MediaHtmlEnhancer.cs` 和 `HtmlMediaMarkup.cs`。流水线接入 `GeneratorPipeline.cs`、`ProcessMediaStage.cs`、`CopyMediaStage.cs` 和 `ComputeFingerprintStage.cs`；主题输入与 Atom 输出涉及 `InputModels.cs`、`ThemeInputWriter.cs` 和 `AtomFeedGenerator.cs`。
- 主题适配涉及 FluidStatic 的项目文件、`FluidStaticRenderer.ContentMapping.cs`、`FluidStaticRenderer.Output.cs`、内置包 `DefaultThemeBundle.cs`，以及 bocchi-mono 的清单、样式和 article、friends、index、notes、standalone-page-about、works 模板。主题版本为 0.5.0。
- 原图保留在工作区，派生缓存按内容 SHA 管理。处理器按 EXIF 方向校正像素，并识别 WebP 与 APNG 动画；APNG 额外检查动画控制块。WebP 单边最多 16,383 像素。超过上限时保留原图，仍输出符合限制的较小档位。
- 真实图片专项 `MediaDerivativeTests.cs` 14/14 通过，覆盖八个 EXIF 方向的实际像素、WebP/APNG 双帧、损坏与截断文件、相同 SHA 的并发生成、等长缓存损坏修复及完整发布流程。Web 专项 36/36 通过，浏览器完成六组检查。HTML、SEO、渲染与升级回归见 `MediaHtmlRenderingTests.cs`、`GeneratorSeoOutputTests.cs`、`FluidStaticRendererTests.cs`、`DefaultThemeBundleUpgradeTests.cs`。

| 总控最终命令 | 退出码 | 结果 |
| --- | ---: | --- |
| `dotnet build Bocchi.slnx -m:1 -nr:false` | 0 | Debug，0 错误；518 条警告均在 Tests |
| `dotnet build Bocchi.slnx -c Release -m:1 -nr:false` | 0 | Release，0 错误；656 条警告均在 Tests |
| `dotnet test --solution Bocchi.slnx --no-build` | 0 | 五项目 534/534，0 失败、0 跳过 |
| `dotnet test --solution Bocchi.slnx -c Release --no-build` | 0 | 五项目 534/534，0 失败、0 跳过 |

两个配置均为 `Src/` 零警告，未报告许可证或 NuGet 警告。对 Generator 及传递依赖运行 `dotnet package list --project Src/Core/Bocchi.Generator/Bocchi.Generator.csproj --no-restore --vulnerable --include-transitive`，退出 0，官方在线源未报告易受攻击包。

### 跨平台发布核验

- NuGet 官方索引中，两个直接包的 3.119.x 最新稳定版均为 3.119.4。HomeServer 的 `project.assets.json` 含 Generator 引入的两个包，以及同版本 macOS、Win32 原生包。[SkiaSharp](https://www.nuget.org/packages/SkiaSharp/3.119.4) · [Linux 原生库](https://www.nuget.org/packages/SkiaSharp.NativeAssets.Linux.NoDependencies/3.119.4)
- Dockerfile 的前端构建阶段使用 Debian Bookworm，最终运行镜像 `mcr.microsoft.com/dotnet/aspnet:10.0` 基于 Ubuntu 24.04 Noble。镜像发布目标为 Linux amd64、arm64。[微软镜像说明](https://learn.microsoft.com/en-us/dotnet/core/compatibility/containers/10.0/default-images-use-ubuntu)
- 在隔离源码副本中，对 HomeServer 执行框架依赖型 Release 发布（`dotnet publish -c Release -r <RID> --self-contained false`）。`linux-x64`、`linux-arm64`、`win-x64`、`osx-arm64` 四次均退出 0。逐项核对发布目录、`.deps.json` 与 NuGet 原生文件字节，两个 Linux 产物分别含 x86-64 和 AArch64 ELF，Windows 含 PE x64 DLL，macOS 含 arm64/x86_64 通用 dylib。
- macOS ARM64 真机已从发布目录实际加载原生库并读取版本 119.0。Linux 和 Windows 的证据范围为交叉发布及产物检查。本机没有 Linux 容器引擎或虚拟机，因此未执行 Linux 运行冒烟。
