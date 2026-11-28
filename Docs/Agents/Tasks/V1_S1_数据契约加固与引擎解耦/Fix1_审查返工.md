# Fix1：带语言前缀的作品详情页分类链接

**已关闭。** 总控于 2026-11-27 完成本机复验。

合流复审核对了 T2 第六节的观察。T2 已输出正确的作品分类页，但 T3 的公共 Liquid 字段 `item.categoryUrl` 依赖详情 URL 是否以 `/works/` 开头来区分内容类型。语言前缀会使作品落入文章分支，导致详情页上的分类链接指向文章分类。

**责任范围**：T3 公共引擎，主要涉及 `Src/Themes/Bocchi.Theme.FluidStatic/FluidStaticRenderer.ContentMapping.cs` 和 `Tests/Bocchi.Generator.Tests/FluidStaticRendererTests.cs`，由引擎执行方修复。

## 复验用例

- **Work**：渲染带语言前缀且有分类的作品详情，通过模板输出 `item.categoryUrl`，断言链接落在作品分类路径 `/works/categories/{slug}/`。
- **Post**：渲染同样带语言前缀且有分类的文章详情，断言同一模板字段仍指向文章分类路径 `/posts/categories/{slug}/`。两组用例同时检查生成页面中的真实链接。

## 关闭依据

第三方模板渲染英文详情页时，Work 的 `item.categoryUrl` 输出 `../../../works/categories/tools/`，Post 输出 `../../../posts/categories/tools/`。FluidStatic 专项 21/21 通过，退出码 0。全量测试结果见 [本步验收记录](./README.md)。
