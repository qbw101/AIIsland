# AIIsland/AISmartClass

为你的校园课表注入 AI 智能 ✨ AIIsland 是 ClassIsland 插件，提供校园提醒、学习组件、考试模式和岛上助手。[ClassIsland 项目](https://github.com/ClassIsland/ClassIsland)

**适用环境**　Windows · ClassIsland 2.x · AIIsland `2.0.1.0` 正式版

[安装与上手](https://github.com/qbw101/AIIsland/blob/main/README.md#安装与上手) · [岛上助手](https://github.com/qbw101/AIIsland/blob/main/README.md#岛上助手) · [考试模式](https://github.com/qbw101/AIIsland/blob/main/README.md#考试模式) · [功能展示](https://github.com/qbw101/AIIsland/blob/main/README.md#功能展示) · [插件 API](https://github.com/qbw101/AIIsland/blob/main/README.md#插件-api) · [更新日志](https://github.com/qbw101/AIIsland/blob/main/CHANGELOG.md)

## 关于名称

| 场景 | 名称 |
| --- | --- |
| 用户可见显示名（插件列表、组件库、设置页） | **AIIsland** |
| 技术标识符（程序集名、命名空间、插件 ID、DLL 文件名） | `ClassIsland.AISmartClass` |

早期开发代号为 `AISmartClass`。现在插件显示为 **AIIsland**，原有技术标识符继续用于配置、代码和插件清单。

## 安装与上手

1. 在「ClassIsland 设置 → 插件 → 插件市场」搜索 **AIIsland**，选择与宿主兼容的版本。如果已取得 `.cipx` 安装包，可从「插件 → 更多选项 → 从本地安装」选择文件。安装或更新后重启 ClassIsland。
2. 首次安装时，跟随 AIIsland 欢迎向导配置模型接口。可选择「仅 Agent」或「全量功能」。首次完成设置后，如果尚未打开过 Agent 欢迎向导，会询问是否打开。已有 AIIsland 配置的用户升级后，在 ClassIsland 课表主界面显示时会自动打开尚未看过的 Agent 欢迎向导。
3. 在向导的使用前检查中查看「✓ 已完成」和「○ 未完成」。检查项包括模型连接、Agent 后端、联网搜索、网页读取、读图能力、课表、组件、外部插件授权、语音和快捷键。可在这一页按需开启默认关闭的「桌面悬浮按钮」。手动测试会弹出 Toast 提示，后续页面可查看或练习快捷键。
4. 在组件库添加「AIIsland 岛上助手」，按 `Ctrl+Alt+A` 打开聊天窗口。可以先问「我下一节是什么课？」。

安装包包含 AgentHost。已有兼容的 .NET 时会直接使用。打开「ClassIsland 设置 → AIIsland Agent 设置 → 查看使用引导 → 配置检查」，点击「运行时安装」查看安装窗口。Windows 和 macOS 缺少运行时时可自动下载安装到当前用户目录，也可以手动下载。Linux 安装窗口会识别发行版，按步骤提供可单独复制的命令。安装后点击「重新检测」。

## 目前已实现的功能

![甘雨插画](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/ganyu2.png?sign=6K5ByOZ9e5fGcpCQTCqvuI3FP8XZvMNG7-MJnDbaVss%3D%3A0)

### 提醒

| 功能 | 触发时机 | 说明 |
| --- | --- | --- |
| 智能每日简报 | 第一节课前 5 分钟 | 结合课表、天气和自定义提醒生成简报，可加入新闻和生日祝福 |
| 课间贴心提醒 | 课间开始时 | 根据前后课程和天气生成提醒 |
| 放学贴心总结 | 最后一节课结束时 | 总结今日课程，提醒值日，并给出明日准备建议 |
| 播放岛 | 课外时间检测到电脑开始播放音乐时 | 展示歌曲相关信息 |
| 换课提醒 | 检测到临时换课时 | 直接提示课表变动，无需调用 AI |
| 语音播报 | 随提醒触发 | 可选开启，默认关闭 |
| 自定义提醒 | 一次性、每日重复或指定科目的课前 | 可设置提醒内容，并随时编辑、停用或删除 |

AI 请求失败时会显示具体原因，例如密钥无效、超时或限流。

### 组件

| 组件库显示名称 | 功能 |
| --- | --- |
| AIIsland 课表总结 | 用一句话解读当日课表 |
| AIIsland 作业量估算 | 按课程类型估算当日作业量 |
| 课时倒计时 | 实时显示当前课时的剩余时间 |
| AIIsland 贴心提示 | 上课时显示学习提示，换课时更新 |
| 难度与番茄钟 | 显示当日课程难度和建议专注时长 |
| AIIsland 岛上助手 | 显示录音、处理进度、待确认操作和简短回答 |

### 岛上助手

- **文字与语音**。在窗口打字，或按住快捷键说话，松开后在本机转写。语音模型可在首次录音或向导中下载，也可用桌面麦克风按钮录音。
- **附件与截图**。支持文本、代码、PDF、Word、Excel、PowerPoint 和 PNG、JPEG、WebP。读图和截图提问需要支持视觉的模型。PDF 按文字层读取，扫描件暂不支持 OCR。
- **课表与 ClassIsland 设置**。查询课表和已授权的值日名单。调课、修改宿主设置或自动化规则前会显示确认卡片。
- **会话与上下文**。支持多个会话、本机历史、重新生成、思考强度和上下文占用查看。长对话可自动整理较早的内容。

#### 本机文件与 Office

选择工作区后可按相对路径读写文件。也可以提供本机绝对路径，搜索、读取和修改工作区外的 UTF-8 文本及受支持的 Office 文件。访问工作区外的文件时会显示完整路径并请求确认，写入前可预览改动。

助手可修改 Word 文字、Excel 单元格值和 PowerPoint 文本，也可生成可编辑的 PPTX。首次使用 Office 工具会获取并校验 OfficeCLI。新建 PPTX 默认保存到当前工作区，未选择工作区时保存到系统「文档」下的 `AIIsland` 文件夹。

#### 默认快捷键

| Windows 全局快捷键 | 操作 |
| --- | --- |
| `Ctrl+Alt+A` | 打开助手或查看完整回答 |
| 按住 `Ctrl+Alt+Space` | 开始录音，松开后转写 |
| `Ctrl+Alt+Enter` | 发送待确认的转写，或允许当前操作 |
| `Ctrl+Alt+C` | 拒绝待确认的转写或操作 |
| `Ctrl+Alt+Backspace` | 取消任务或清除尚未发送的投递附件 |
| `Ctrl+Alt+S` | 打开截图选择器，需先检测模型支持读图 |
| `Ctrl+Alt+U` | 打开置顶文件投递窗 |
| `Ctrl+Alt+R` | 重新生成最近一次回答 |

窗口内按 `Enter` 发送、`Shift+Enter` 换行、`Ctrl+U` 添加附件。全局组合键可在「AIIsland agent设置 → 快捷键与使用方式 → 配置全局快捷键」修改。

### 考试模式

| 功能 | 说明 |
| --- | --- |
| 同步 ClassIsland 档案 | 使用当前课表和时间布局 |
| 考试大屏 | 显示科目、时间、倒计时、进度、下一项提醒、听力状态和考试材料 |
| 考试控制中心 | 集中管理时间来源、提醒、听力播放、考试信息和运行诊断 |
| 时间来源与校准 | 可选偏移时间或精确时间，按考试铃声校准偏移。检测到标准时间偏差超过 30 秒时会提示校准 |
| 原生考试提醒 | 通过 ClassIsland 发出考前、开考、剩余时间和结束提醒 |
| 全屏提醒浮层 | 页面顶部置顶显示，可开关并设置停留 3–60 秒 |
| 提醒过滤 | 可在考试期间仅保留考试提醒和地震预警，退出后恢复 |
| 听力与考前准备 | 开考前 5 分钟提示准备材料和听力文件。支持进度、音量和定时播放 |
| 考试材料 | 按场次记录试卷、答题卡页数和草稿纸状态，在当前网页临时保留 |

### 其他功能

- **模型能力**。AIIsland 设置页可检测模型是否支持读图，也可配置深度思考和推理强度。
- **联网搜索与网页读取**。启用对应开关后，模型可以搜索资料或读取网页，并在回答中标注来源。联网搜索默认关闭。
- **统一时间来源**。可在 ClassIsland 时间与系统时间之间切换，供日常功能统一使用。

### Skill 与 MCP

在「AIIsland agent设置 → 打开扩展管理」添加本机 Skill 或 MCP 服务，也可以通过「AI 快速导入」把配置交给岛上助手。MCP 支持本机 stdio 和远程 Streamable HTTP，可按需启用服务工具。

- **录入 Token**。AI 导入远程服务时，在本机密码框输入 Bearer Token。已有服务可以点击「设置 Token」更新并测试。Token 保存到当前 Windows 账户的凭据管理器，已有环境变量配置仍可使用。
- **移除服务**。确认框会显示服务名称。确认后移除服务，并清理对应的本机凭据。导入和测试结果会弹出 Toast 提示。

### 匿名遥测与数据

- 「AIIsland 设置 → 更多选项 → 诊断与遥测」可分别管理「匿名遥测」与「崩溃时附带日志」。遥测默认开启，用于统计运行状态、收集错误和崩溃信息。
- 运行诊断包括版本、系统语言、异常类型和堆栈。崩溃日志可能含有本机文本，可单独关闭附带日志。关闭遥测后会停止遥测连接。[遥测说明](https://github.com/qbw101/AIIsland/blob/main/TELEMETRY.md)
- 录音在本机转写。默认开启的「AI 整理识别文字」会在你确认发送前把转写文字交给当前模型整理，可在 Agent 设置关闭。
- 添加附件时在本机读取，发送消息时才向当前模型接口提交提取的文字或原始图片。会话默认保存在插件配置目录，可关闭历史保存。

## 功能展示

### 欢迎向导、岛上助手与组件

**欢迎向导**

![AIIsland 欢迎向导](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E6%AC%A2%E8%BF%8E%E5%90%91%E5%AF%BC.png?sign=HqZAe9cEQYRGWjBv8znE1m32SHMAz4kRQGJR7SQ8t7U%3D%3A0)

**岛上助手**

![岛上助手对话窗口](https://image.qbwnas.top/openlist/d/island-assistant.png)

**学习组件**

![课表总结、作业量估算、学习提示和倒计时组件](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E7%BB%84%E4%BB%B6.png?sign=QfY-e4BB0cqPdMrByBM_3ZPu66DY0q7ujYIdVjeuWy8%3D%3A0)

### 提醒界面

**智能每日简报**

![智能每日简报](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E6%99%BA%E8%83%BD%E6%AF%8F%E6%97%A5%E7%AE%80%E6%8A%A5.png?sign=TaipzHevGipcxoYlvAEhO0NcfcbOedjm8Mb2etZDjHE%3D%3A0)

**课间贴心提醒**

![课间贴心提醒](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E8%AF%BE%E5%89%8D%E6%8F%90%E9%86%92.png?sign=iGUOB4bTmpDoA5S5vaItNyk7PYafPzVz83LSlh5oQ1w%3D%3A0)

**放学贴心总结**

![放学贴心总结](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E6%94%BE%E5%AD%A6%E6%80%BB%E7%BB%93.png?sign=_LCgKfxKbB44QeUyjfe-cv5wkuYQ5LxfgoRvr3KcY34%3D%3A0)

**换课提醒**

![换课提醒](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E6%8D%A2%E8%AF%BE%E6%8F%90%E9%86%92.png?sign=u6ksJ-zHjJRqZMTPpWcsaxmNH-7flD2LDuTMMKPswGA%3D%3A0)

**自定义提醒**

![自定义提醒](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E8%87%AA%E5%AE%9A%E4%B9%89%E6%8F%90%E9%86%92.png?sign=6OB-nYMiakO2ujRDQZvC45DSYmpgtqpe4ImyBHBsoJ4%3D%3A0)

**播放岛**

![播放岛](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E6%92%AD%E6%94%BE%E5%B2%9B.png?sign=UxafYI2ephvW4YGRYmBl0mSLRxb9ris1eqF_HVpgZVo%3D%3A0)

### 考试大屏

![考试大屏、倒计时和材料面板](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/%E8%80%83%E8%AF%95%E6%A8%A1%E5%BC%8Fnew.png?sign=xjoeooJ2miJ-4LDaXxU4sKAhiWAg6dVLqdmRX2FWoTY%3D%3A0)

## 插件 API

其他 ClassIsland 插件可调用 AIIsland 的公开 API。接口用法和完整类型见随插件分发的文档。[插件 API 文档](https://github.com/qbw101/AIIsland/blob/main/PLUGIN-API.md)

| 能力 | 接口与字段 |
| --- | --- |
| 图片识别 | `ChatWithImageAsync` 接收图片字节，`SupportsVision` 和 `VisionSupportLevel` 用于检查模型能力 |
| 深度思考 | 通过 `AIIslandChatOptions.EnableDeepThinking` 和 `ThinkingEffort` 按请求控制推理，`Reasoning` 返回思考内容 |
| 流式响应 | `ChatStreamAsync` 和 `ChatWithImageStreamAsync` 分开推送正文与思考增量，`AIIslandStreamUpdate` 提供完整快照 |
| 联网搜索 | `AIIslandChatOptions.EnableWebSearch` 按次开启，`UsedWebSearch`、`WebSources` 和 `SearchQuery` 返回检索结果信息 |

## 外部插件集成

可在欢迎向导或设置页授权访问已安装的插件。

| 插件 | 用途 |
| --- | --- |
| BirthdayIsland | 读取当天生日名单，用于每日简报里的生日祝福 |
| DutyIsland、DutyList、ExtraIsland | 读取值日安排，用于放学总结，也可在岛上助手中查询 |

## 后续计划

![甘雨插画](https://image.qbwnas.top/openlist/d/%E5%9B%BE%E5%BA%8A/ganyu1.png?sign=XT0Dolm9YWKTcRjMosh337Nr5JqozRG27SbPMpxE2-4%3D%3A0)

持续完善岛上助手和校园功能的使用体验。预发布版本、近期改动与下一轮计划见更新日志。[更新日志](https://github.com/qbw101/AIIsland/blob/main/CHANGELOG.md)

## 依赖

| 直接依赖 | 版本 | 许可证 |
| --- | --- | --- |
| [ClassIsland.PluginSdk](https://github.com/ClassIsland/ClassIsland) | 2.0.0.2 | LGPL-3.0-only |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.2.2 | MIT |
| [NPSMLib](https://github.com/ADeltaX/NPSMLib) | 0.9.14 | MIT |
| [SmartReader](https://github.com/strumenta/SmartReader) | 0.11.1 | Apache-2.0 |
| [System.Diagnostics.EventLog](https://github.com/dotnet/runtime) | 8.0.1 | MIT |
| [Markdig](https://github.com/xoofx/markdig) | 0.43.0 | BSD-2-Clause |
| [PdfPig](https://github.com/UglyToad/PdfPig) | 0.1.16 | Apache-2.0 |
| Microsoft.Web.WebView2 | 1.0.3650.58 | 见包内许可 |

可在「AIIsland 设置 → 更多选项 → 开源库与许可」查看直接和间接依赖的版本、来源与包内许可，支持按库名和许可证搜索。

开发时安装 .NET 8 SDK，在插件源码目录运行构建。

```powershell
dotnet build ClassIsland.AISmartClass.csproj -c Release
```

使用 `dotnet build ClassIsland.AISmartClass.csproj -c Release -p:CreateCipx=true` 打包。安装包输出到 `dist/ClassIsland.AISmartClass.cipx`。

在含 `scripts` 目录的 AIIsland 开发工作区，升级依赖后可更新或检查随插件分发的许可清单。

```powershell
dotnet restore ClassIsland.AISmartClass/ClassIsland.AISmartClass.csproj
./scripts/Update-OpenSourceNotices.ps1
./scripts/Update-OpenSourceNotices.ps1 -Check
```

项目使用 GNU GPL v3，第三方库适用各自的许可。感谢鸿蒙图标资源与 Fluent UI System Icons。[项目许可证](https://github.com/qbw101/AIIsland/blob/main/LICENSE)

> 本插件代码由 AI 辅助生成，作者负责需求设计、调试验证与发布。
