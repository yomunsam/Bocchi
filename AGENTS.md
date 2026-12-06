
# 工程约定

1. 开发阶段的内网测试，admin账号应该是: `admin`, 密码: `admin123`；这个约定用于开发环境下的手动注册和登录流程，不是种子数据。
2. UI应兼容多语言、无障碍、移动端适配。

## UI要求

- Avoid unnecessary secondary labels and descriptions. Let the layout do the explaining.（严禁无意义的副标题、同义反复的区块说明和把需求/字段定义印在界面上的解释文字，让布局、层级与控件本身自解释）
- 显示在UI上的描述性文字，应参考`humanizer` skills
- 语言：`zh-CN`, `en-US`, `ja-JP`
- 主题：
    - Dark mode / Light mode / Auto 三切换
    - 多配色方案可选（每套配色方案都有Dark mode）


# 约束

## 编写注释

在合理位置使用华语编写注释，包括：

- `class`, `enum`, `struct`, public property 的 xml格式注释
- 通用定义性质的字段
- 关键流程、复杂代码的解释

## 初期状态

当前项目位于开发初期，任何需要修改的地方直接修改，不写兼容旧逻辑、旧数据的代码。

## 杂项

- 禁止未经商议的修改AGENTS.md文件

## 禁止手写本该生成的代码

禁止手写包括且不限于数据库迁移等本该由工具生成并管理的代码