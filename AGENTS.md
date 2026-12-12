# AIIsland 预发布版本规范

## 每轮代码交付

1. 根据仓库最新的 `Version.props` 和 `CHANGELOG.md` 确定版本。每次交付一轮代码、测试代码或影响运行的配置与资源时，默认交付预发布版本。同一阶段的 `AIIslandVersionSequence` 加 1，例如 `2.0.0-alpha.1` → `2.0.0-alpha.2`。同一轮内的反复编译和修订使用同一个版本号，纯文档改动沿用当前版本。
2. 运行 `dotnet msbuild ClassIsland.AISmartClass.csproj -getProperty:Version,AIIslandManifestVersion`。把 `AIIslandManifestVersion` 填到 `manifest.yml` 的 `version`，并在 `CHANGELOG.md` 顶部用发布标签新增这一轮的变更记录。`apiVersion` 记录 ClassIsland API 兼容性，只在目标 API 变化时更新。
3. 构建并执行相关验证。在交付说明中写明完整版本号和实际验证结果。构建会核对清单，插件与 AgentHost 都从 `Version.props` 读取版本。

## 测试版与正式版

- 使用 `MAJOR.MINOR.PATCH-阶段.序号`。破坏公开 API 兼容性时升主版本，兼容地添加功能时升次版本，兼容地修复缺陷时升修订号。已发布版本的内容和标签保持原样。确定新一轮的目标正式版时，先选好三段核心号，再从预发布阶段开始。[SemVer 2.0.0](https://semver.org/lang/zh-CN/spec/v2.0.0.html)
- AIIsland 使用 `alpha` 表示开发测试，`beta` 表示扩大测试，`rc` 表示发布候选。经确认进入下一阶段时，把 `AIIslandVersionStage` 改为目标阶段，序号从 `1` 起。经用户批准发布正式版时使用 `stable` 和序号 `0`，产品版本显示为 `MAJOR.MINOR.PATCH.0`。发布后继续开发时先选下一个目标核心号。
- 对外发布测试包时，Git 标签为 `vMAJOR.MINOR.PATCH-阶段.序号`，GitHub Release 标记为预发布，发到测试渠道。正式版的插件显示版本、包内清单版本、Git 标签和 GitHub Release 标签统一使用 `MAJOR.MINOR.PATCH.0`。ClassIsland 插件市场只应匹配末段为 `0` 的正式版标签，版本由 Release 标签自动生成。除非有特殊需要，市场索引清单省略 `version`。本地代码交付和提版本不触发发布。[GitHub Release 说明](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

## ClassIsland 兼容版本

ClassIsland 清单和 Windows `FileVersion` 使用四段数字，前三段沿用核心号，第四段按下表转换。预发布序号取 `1` 至 `19999`。同一核心号的测试包可能比正式版拥有更大的清单版本号。程序集绑定版本在同一核心号下使用 `MAJOR.MINOR.PATCH.0`。[ClassIsland 插件清单](https://docs.classisland.tech/dev/plugins/create-project.html) · [.NET 版本管理](https://learn.microsoft.com/dotnet/standard/library-guidance/versioning)

| 产品版本示例 | 第四段 | 清单与文件版本示例 |
| --- | --- | --- |
| `2.0.0-alpha.1` | 序号 | `2.0.0.1` |
| `2.0.0-beta.1` | `20000` 加序号 | `2.0.0.20001` |
| `2.0.0-rc.1` | `40000` 加序号 | `2.0.0.40001` |
| `2.0.0.0` | `0` | `2.0.0.0` |
