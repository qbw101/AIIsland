# 匿名遥测：在线状态 / 错误 / 崩溃

AIIsland 内置的遥测模块，用于回答三个问题：

1. **现在有多少人在用？** —— TCP 长连接 + 30 秒心跳，服务端按连接判定在线。
2. **用户遇到了什么错误？** —— `Logger.Error` 全量旁路 + 业务代码显式上报，服务端按指纹聚合。
3. **是不是插件把 ClassIsland 搞崩了？** —— 未处理异常即时上报；进程被直接干掉时，下次启动补报现场（日志尾 + Windows 事件日志 + 转储信息）。

传输方式：**插件 → 服务器走裸 TCP（NDJSON 长连接）**，浏览器 → 服务器走 HTTP。服务器代码见独立仓库目录 `telemetry-server/`。

---

## 1. 代码位置

| 文件 | 职责 |
|---|---|
| `Models/TelemetrySettings.cs` | 配置项（开关 / 是否附带日志）与内置接入点常量（域名 / 端口 / 令牌） |
| `Services/Telemetry/TelemetryProtocol.cs` | 帧与负载定义、序列化选项 |
| `Services/Telemetry/TelemetryClient.cs` | TCP 连接、握手、断线重连、发送队列、bye |
| `Services/Telemetry/TelemetryService.cs` | 生命周期、心跳、错误/崩溃上报、标记文件、崩溃 spool |
| `Services/Telemetry/CrashForensics.cs` | 日志尾 / Windows 事件日志 / CrashDumps 取证 |
| `Services/Logger.cs` | 新增 `ErrorReported` 事件，把已有错误日志接到遥测 |
| `Plugin.cs` | 创建服务、启动/关闭、设置同步 |
| `Views/SettingsPages/AISettingsPage.axaml(.cs)` | 「更多选项 → 诊断与遥测」二级设置分组 |

```
ClassIsland
  └─ Plugin.Initialize → new TelemetryService(settings, PluginConfigFolder, persist)
        └─ PluginInitializer.StartAsync → telemetry.Start()
              ├─ TelemetryClient（TCP，自动重连，队列上限 512，满了丢最旧）
              ├─ 心跳循环（30s，同时刷新本地标记文件）
              ├─ Logger.ErrorReported → 错误上报（同问题 5 分钟去重）
              ├─ AppDomain / Dispatcher → 崩溃上报，TaskScheduler → 有插件堆栈的错误
              └─ 启动时按进程 ID 与时间核对上次会话的 Windows 崩溃证据
```

## 2. 上报什么、不上报什么

| 上报 | 不上报 |
|---|---|
| 匿名安装 ID（首次启动随机生成）、会话 ID | 用户名、QQ、邮箱、机器码、硬件序列号 |
| 插件版本、ClassIsland 版本、Windows 版本、系统语言 | 课表内容、课程名、同学姓名、值日生名单 |
| 主界面布局是否包含「岛上助手」组件（true / false / 未知） | 组件设置内容、聊天内容、语音、文件 |
| AI 接口域名（如 `api.deepseek.com`，不含路径与 Key） | API Key、完整接口地址、请求体 |
| 异常类型、消息、堆栈、发生场景、自定义上下文 | 提示词、AI 回复、聊天记录、AI 调用日志全文 |
| 崩溃前后的相关 ClassIsland 错误日志、Windows 崩溃记录和转储元数据（可在设置里关闭） | 转储文件、本地文件内容、剪贴板、截图 |

- 日志尾部**可能**包含课表名称等本地文本，因此设置页提供「崩溃时附带日志」开关，默认开启、可随时关闭。
- 所有上报内容都会经过一次密钥清洗（`sk-*`、`apiKey=…`、`Bearer …` 会被替换成 `***`）。
- IP 只在内存里用于排查，落库时打码成 `1.2.3.x`，不存完整地址。

## 3. 配置

设置页 → **更多选项** → **诊断与遥测**（二级折叠菜单）：

| 项 | 说明 |
|---|---|
| 匿名遥测 | 总开关，关闭后不建立任何连接 |
| 崩溃时附带日志 | 关闭后崩溃只上报异常本身 |

服务器地址、端口与接入令牌不再暴露给用户，写死在 `Models/TelemetrySettings.cs` 的常量里：

| 常量 | 值 |
|---|---|
| `DefaultServerHost` | `cn-sh-5.qwq.fan` |
| `DefaultServerPort` | `49058` |
| `DefaultToken` | `tlm_14qXkdcbCB8dr5CPSx6ztiZQcsqEE3s1` |

对应 `aisettings.json`：

```json
{
  "telemetry": {
    "enabled": true,
    "serverHost": "cn-sh-5.qwq.fan",
    "serverPort": 49058,
    "token": "tlm_14qXkdcbCB8dr5CPSx6ztiZQcsqEE3s1",
    "includeLogTail": true,
    "installId": "9c5a7e32…",
    "reportCrashes": true
  }
}
```

> **换接入点**：只改 `TelemetrySettings` 里的三个常量。旧配置若仍是早期默认的 `telemetry.qbwnas.top:9700` 或地址为空，`MigrateAISettings` 会在启动时自动改写成内置接入点；令牌为空也会补齐。
>
> 令牌随源码公开，任何人拿到都能伪造上报。它是「接入凭证」而非「读取凭证」，仪表盘与数据库权限另由服务器控制。

## 4. 三条上报链路

### 4.1 在线

- 连接建立后发 `hello`（携带版本、系统、语言、是否首次运行）。
- 每 30 秒发 `heartbeat`，服务器刷新 `last_seen`。
- 退出时 `PluginInitializer.StopAsync` 发 `bye`，服务器标记 `graceful`。
- 服务器判定：连接存活，或断开未超过 75 秒宽限。

### 4.2 错误

已有代码里所有 `Logger.Error(...)` 会自动进入遥测，不需要逐个改：

```csharp
Logger.Error($"保存设置失败: {ex.Message}");   // 自动上报
Logger.Error(ex, "AI 调用失败");               // 自动上报（带堆栈）
```

业务代码想补充上下文时：

```csharp
try
{
    await _aiService.SendAsync(prompt);
}
catch (Exception ex)
{
    TelemetryService.Current?.ReportError(ex, "AI 调用", new Dictionary<string, string>
    {
        ["model"] = _settings.Model,
        ["elapsedMs"] = sw.ElapsedMilliseconds.ToString()
    });
    throw;
}
```

按来源、场景、根异常类型、故障位置、插件调用位置和消息去重，同一错误五分钟内上报一次。上下文中的 `attribution` 区分 AIIsland 故障位置、插件参与的调用链、由插件记录的错误、外部来源和未知来源。HTTP 状态、网络超时和磁盘空间不足等可识别原因会写入上下文。

### 4.3 Agent 诊断

Agent 报错与任务未完成分别上报。诊断记录包含本轮运行 ID、阶段、原因、异常类型和可用的 HTTP 状态。任务没有交付时，包括模型截断、缺少必要信息或工具无法完成，Agent 通过结构化结果记录原因枚举。用户主动取消不计为失败。

断线期间，Agent 诊断暂存在插件配置目录的遥测文件夹，重连后补传。Agent 设置中的「自动上传未完成任务的脱敏问答」默认关闭。开启后，未完成任务会附带本轮问题及模型已生成的正文。助手每条已结束的回答旁都有「反馈」，提交前会显示本机脱敏结果。问题最多保留 12,000 个字符，正文最多保留 24,000 个字符。自动上报和用户反馈均排除工具参数、思考过程、附件内容和其他轮次。日志网页可按 Agent 报错、任务未完成或 Agent 反馈筛选。

### 4.4 崩溃

| 场景 | 机制 |
|---|---|
| 托管未处理异常 | `AppDomain.CurrentDomain.UnhandledException` 在进程终止时上报。保留插件相关或归因待定的崩溃，过滤取消和可定位到外部调用链的异常，同步等待最多 4 秒 |
| Avalonia UI 线程异常 | `Dispatcher.UIThread.UnhandledException` 采集未标记为已处理的异常，与进程级回调共用同一异常的去重记录 |
| 进程被直接终止 / 原生崩溃 | 启动时对照上次 `session.json` 的进程 ID、最后心跳和下一进程启动时间。开启崩溃附件时，匹配到 Windows 应用程序崩溃记录或该进程的转储才补报 |

崩溃帧会先落盘到 `Data/telemetry/crash-*.json`，发送成功后再删除；发送失败则留到下次启动补传（最多 20 条）。

### 4.5 功能启用标记（岛上助手）

`hello` 与 `heartbeat` 负载新增可空布尔字段 `islandAssistantEnabled`：

```json
{ "type": "heartbeat", "data": { "uptimeSeconds": 30, "state": "running", "pending": 0, "islandAssistantEnabled": true } }
```

- **判定**：ClassIsland 当前主界面布局中存在 `AIIsland 岛上助手` 组件（GUID `11000000-0000-0000-0000-000000000007`）。只看布局，不读取组件设置、聊天内容或语音数据。
- **未知**：组件服务尚未就绪或反射读取失败时不发送该字段（序列化时省略），服务端应按 `null` 处理，不能并入“未启用”。
- **刷新**：每次 `hello` 及每 30 秒 `heartbeat` 重新读取；用户添加/移除组件后，服务端在下一个心跳即可看到变化。
- **旧客户端**：不包含该字段，服务端需保持兼容。
- **统计口径**：按 `installId` 去重，取该安装最近一次非空值；建议展示“最近 30 天活跃安装中启用的数量与占比”，而不是在线连接数。

## 5. 本地文件

| 路径 | 内容 |
|---|---|
| `Data/telemetry/session.json` | 当前或上次会话标记，包括会话 ID、进程 ID、会话起始时间、最后心跳、已采集崩溃时间和退出状态 |
| `Data/telemetry/crash-*.json` | 待补传的崩溃负载 |

删掉这两个文件不会影响插件，只会丢失一次崩溃补报。

## 6. 自测

1. 启动服务器：`cd telemetry-server && dotnet run`。
2. 本机联调时直接改 `aisettings.json` 的 `serverHost` / `serverPort` 指向 `127.0.0.1` / `9700`（设置页已不提供这两个输入框），保存后重启 ClassIsland。
3. 插件日志出现「已连接遥测服务器」，仪表盘「在线」页应出现本机会话。
4. 验证退出过滤：通过任务管理器结束 ClassIsland，再启动。单凭未正常退出不会生成崩溃记录。使用测试机上的 Windows 崩溃事件或转储核对有证据的补报。

命令行联调（不需要 ClassIsland）：

```bash
cd telemetry-smoke
dotnet run              # 正常连接 → 测试事件 + 一条错误 → 正常退出
dotnet run -- --crash   # 直接杀进程；再运行一次 dotnet run 验证崩溃补报
```

## 7. 行为边界

- 所有网络操作在后台线程，队列非阻塞：网络断了不会卡住 ClassIsland 主线程。
- 重连退避 3s → 6s → 12s → 24s → 48s → 60s；令牌错误时停止重试，等待下一版内置接入点更新。
- 上报失败不影响任何业务逻辑，`Logger` 的旁路回调包在 try/catch 中。
- 服务器不可达时插件只保留一个后台重连任务，无日志刷屏（只在状态变化时记录一行）。
