using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Telemetry;

/// <summary>
/// 匿名遥测：会话在线状态、插件错误、崩溃现场。
/// 只上报运行元数据与异常信息，不上报课表内容、提示词、API Key 或任何账号标识。
/// </summary>
public sealed class TelemetryService : IAsyncDisposable
{
    private const int HeartbeatSeconds = 30;
    private const string MarkerFileName = "session.json";

    private static readonly Regex SecretPattern = new(
        """(?i)\b(?:sk-|mcp(?:code)?_)[A-Za-z0-9_-]{8,}|(?<prefix>\b(?:Bearer|Basic)\s+)[A-Za-z0-9._~+/=-]+|(?<prefix>["']?\b(?:api[-_ ]?key|access[-_ ]?token|token|password|secret)\b["']?\s*[:=]\s*)(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s&,;\}"']+)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HttpStatusPattern = new(@"API 返回 HTTP (?<status>[1-5][0-9]{2})\b", RegexOptions.Compiled);

    private readonly string _configDirectory;
    private readonly string _spoolFolder;
    private readonly Action _persistSettings;
    private readonly object _sync = new();
    private readonly object _markerGate = new();
    private readonly Dictionary<string, long> _recentReports = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<Exception, object> _capturedExceptions = new();
    private readonly ConcurrentDictionary<string, byte> _activeCrashReports = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _agentSpoolGate = new(1, 1);
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    private TelemetrySettings _settings;
    private TelemetryClient? _client;
    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;
    private long _frameSeq;
    private bool _started;

    // 最近一次「真正用于建连」的端点快照。注意：_settings 与设置页共享同一实例，
    // 用户改完设置后对象内的值早已是新值，直接拿 _settings 前后对比永远相等，
    // 必须用这份快照才能判断端点是否真的变化。
    private string _activeHost = "";
    private int _activePort;
    private string _activeToken = "";
    private bool _activeEnabled;
    private bool _hooked;
    private bool _isFirstRun;
    [ThreadStatic] private static bool _reportingFromLogger;
    private bool _cleanExit;
    private DateTimeOffset? _observedCrashAt;
    private string _statusText = "未启用";
    private readonly string _pluginVersion;
    private readonly string? _ciVersion;
    private readonly string _osName;

    public TelemetryService(TelemetrySettings settings, string dataFolder, Action persistSettings)
    {
        _settings = settings;
        _configDirectory = dataFolder;
        _spoolFolder = Path.Combine(dataFolder, "telemetry");
        _persistSettings = persistSettings;
        _pluginVersion = ResolvePluginVersion();
        _ciVersion = ResolveClassIslandVersion();
        _osName = ResolveOsName();
    }

    /// <summary>当前运行的遥测服务，供设置页与 Logger 钩子使用。</summary>
    public static TelemetryService? Current { get; private set; }

    public string StatusText => _statusText;

    public bool IsConnected => _client?.State == TelemetryConnectionState.Connected;

    public string SessionId => _sessionId;

    public event Action? StatusChanged;

    // ================= 生命周期 =================

    public void Start()
    {
        lock (_sync)
        {
            if (_started) return;
            _started = true;
            Current = this;
            HookCrashHandlers();
            Logger.ErrorReported += OnLoggerError;
        }

        try
        {
            if (!_settings.Enabled)
            {
                SetStatus("未启用");
                return;
            }

            if (!_settings.HasEndpoint)
            {
                SetStatus("未配置服务器地址");
                return;
            }

            EnsureInstallId();
            var previous = ReadMarker();
            var previousCrashed = previous is { CleanExit: false, ProcessId: > 0 } &&
                                  previous.StartedAt > DateTimeOffset.Now.AddDays(-7);

            StartClient();

            if (previousCrashed)
            {
                Logger.Info("[Telemetry] 正在检查上次会话是否有对应的系统崩溃证据");
                _ = Task.Run(() => ReportPreviousSessionCrashAsync(previous!));
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"[Telemetry] 启动失败: {ex.Message}");
            SetStatus("启动失败");
        }
    }

    /// <summary>设置保存后调用；端点或开关变化时自动重连。</summary>
    public void ApplySettings(TelemetrySettings settings)
    {
        var host = (settings.ServerHost ?? "").Trim();
        var port = settings.ServerPort;
        var token = settings.Token ?? "";
        var enabled = settings.Enabled;

        var changed = !string.Equals(_activeHost, host, StringComparison.OrdinalIgnoreCase)
                      || _activePort != port
                      || !string.Equals(_activeToken, token, StringComparison.Ordinal)
                      || _activeEnabled != enabled;

        _settings = settings;
        if (!changed) return;

        _activeHost = host;
        _activePort = port;
        _activeToken = token;
        _activeEnabled = enabled;

        if (!_started) return;

        Logger.Info($"[Telemetry] 配置变化，重启遥测连接 → {host}:{port}（启用={enabled}）");
        _ = Task.Run(RestartAsync);
    }

    private async Task RestartAsync()
    {
        try
        {
            await StopClientAsync("restart").ConfigureAwait(false);

            if (!_settings.Enabled)
            {
                SetStatus("未启用");
                return;
            }

            if (!_settings.HasEndpoint)
            {
                SetStatus("未配置服务器地址");
                return;
            }

            EnsureInstallId();
            StartClient();
        }
        catch (Exception ex)
        {
            Logger.Info($"[Telemetry] 重启失败: {ex.Message}");
        }
    }

    private void StartClient()
    {
        // 记录本次真正生效的端点，供 ApplySettings 判断是否需要重连
        _activeHost = (_settings.ServerHost ?? "").Trim();
        _activePort = _settings.ServerPort;
        _activeToken = _settings.Token ?? "";
        _activeEnabled = _settings.Enabled;

        var client = new TelemetryClient(_activeHost, _activePort, _activeToken, BuildHello);
        client.StateChanged += OnConnectionStateChanged;
        client.Connected += OnConnected;
        SetStatus("连接中…");
        _client = client;
        client.Start();

        _heartbeatCts = new CancellationTokenSource();
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_heartbeatCts.Token));

        WriteMarker(cleanExit: false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(HeartbeatSeconds), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (ct.IsCancellationRequested) break;

            _client?.Enqueue(new TelemetryFrame
            {
                Type = "heartbeat",
                Id = NextFrameId(),
                Data = new HeartbeatPayload
                {
                    UptimeSeconds = UptimeSeconds,
                    State = "running",
                    Pending = _client?.PendingFrames ?? 0,
                    IslandAssistantEnabled = ResolveIslandAssistantEnabled()
                }
            });

            // 每两次心跳（约 1 分钟）刷新一次崩溃标记
            if (++tick % 2 == 0) WriteMarker(cleanExit: false);
            if (IsConnected) _ = FlushAgentSpoolAsync();
        }
    }

    public async Task ShutdownAsync()
    {
        try
        {
            if (_hooked)
            {
                UnhookCrashHandlers();
                Logger.ErrorReported -= OnLoggerError;
            }

            WriteMarker(cleanExit: true);
            try { _heartbeatCts?.Cancel(); } catch { /* ignore */ }
            await StopClientAsync("graceful").ConfigureAwait(false);

            SetStatus("已停止");
        }
        catch (Exception ex)
        {
            Logger.Info($"[Telemetry] 关闭失败: {ex.Message}");
        }
    }

    private async Task StopClientAsync(string reason)
    {
        try { _heartbeatCts?.Cancel(); } catch { /* ignore */ }

        var heartbeatTask = _heartbeatTask;
        _heartbeatTask = null;
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;

        if (heartbeatTask != null)
        {
            try { await heartbeatTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        var client = _client;
        _client = null;
        if (client == null) return;

        try
        {
            await client.StopAsync(new ByePayload
            {
                Reason = reason,
                UptimeSeconds = UptimeSeconds
            }, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Info($"[Telemetry] 断开连接时出错: {ex.Message}");
        }
    }

    // ================= 握手 =================

    private HelloPayload BuildHello() => new()
    {
        InstallId = _settings.InstallId,
        SessionId = _sessionId,
        PluginVersion = _pluginVersion,
        CiVersion = _ciVersion,
        Os = _osName,
        Locale = CultureInfo.CurrentUICulture.Name,
        FirstRun = _isFirstRun,
        AiEndpointHost = ResolveEndpointHost(),
        Client = $"AIIsland/{_pluginVersion}",
        IslandAssistantEnabled = ResolveIslandAssistantEnabled()
    };

    /// <summary>
    /// 以主界面布局是否包含岛上助手组件作为“启用”。组件服务未就绪时返回 null，
    /// 让服务端区分“未启用”和“尚不清楚”，避免启动早期误计。
    /// </summary>
    private static bool? ResolveIslandAssistantEnabled()
        => ComponentDataAccessService.IsComponentInCurrentLayout(IslandAssistant.ComponentId);

    private void OnConnectionStateChanged(TelemetryConnectionState state, string? error)
    {
        switch (state)
        {
            case TelemetryConnectionState.Connected:
                SetStatus("已连接");
                break;
            case TelemetryConnectionState.Connecting:
                SetStatus("连接中…");
                break;
            case TelemetryConnectionState.Unauthorized:
                SetStatus("接入令牌无效");
                break;
            case TelemetryConnectionState.Error:
                SetStatus($"重连中：{Trim(error, 60)}");
                break;
        }
    }

    private void OnConnected()
    {
        _ = Task.Run(FlushCrashSpoolAsync);
        _ = Task.Run(FlushAgentSpoolAsync);
    }

    internal bool CanAutoUploadAgentConversation =>
        CanReport(requireConnection: false) && _settings.AutoUploadAgentConversation;

    internal bool ReportAgentDiagnostic(EventPayload payload)
    {
        try
        {
            if (!CanReport(requireConnection: false)) return false;
            payload.EventId = Guid.NewGuid().ToString("N");
            payload.OccurredAt = DateTimeOffset.UtcNow;
            payload.PluginVersion = _pluginVersion;
            payload.CiVersion = _ciVersion;
            payload.Os = _osName;
            RemoveDisabledAutomaticConversation(payload);
            if (SpoolEvent(payload, "agent", "error") == null)
            {
                if (payload.Source == "agent-feedback") return false;
                RemoveAutomaticConversation(payload);
                Enqueue(payload);
                return false;
            }
            if (IsConnected) _ = Task.Run(FlushAgentSpoolAsync);
            return true;
        }
        catch { return false; }
    }

    private void RemoveDisabledAutomaticConversation(EventPayload payload)
    {
        if (!_settings.AutoUploadAgentConversation) RemoveAutomaticConversation(payload);
    }

    private static void RemoveAutomaticConversation(EventPayload payload)
    {
        var context = payload.Context;
        if (context?.GetValueOrDefault(AssistantConversationReport.UploadField) != AssistantConversationReport.Automatic)
            return;
        context.Remove(AssistantConversationReport.UploadField);
        context.Remove(AssistantConversationReport.QuestionField);
        context.Remove(AssistantConversationReport.AnswerField);
    }

    private void EnsureInstallId()
    {
        if (!string.IsNullOrWhiteSpace(_settings.InstallId)) return;

        _settings.InstallId = Guid.NewGuid().ToString("N");
        _isFirstRun = true;
        try { _persistSettings(); }
        catch { /* 保存失败不影响上报 */ }
        Logger.Info($"[Telemetry] 已生成匿名设备 ID {_settings.InstallId[..8]}");
    }

    // ================= 错误上报 =================

    public void ReportError(Exception ex, string scenario, IReadOnlyDictionary<string, string>? context = null,
        string severity = "error", string source = "handled")
    {
        try
        {
            if (!CanReport()) return;
            var details = TelemetryException.Capture(ex);
            if (details.IsCancellation || (source == "task" && details.PluginFrame == null)) return;
            var payload = BuildPayload(details, scenario, severity, source, context, outer: ex);
            if (ShouldReport(payload)) Enqueue(payload);
        }
        catch
        {
            // 遥测不能影响业务流程。
        }
    }

    public void ReportMessage(string message, string scenario, Exception? ex = null,
        string severity = "warning", string source = "logger")
    {
        try
        {
            if (!CanReport()) return;
            var details = ex != null ? TelemetryException.Capture(ex) : null;
            if (details?.IsCancellation == true) return;
            var payload = BuildPayload(details, scenario, severity, source, null, message, ex);
            if (ShouldReport(payload)) Enqueue(payload);
        }
        catch
        {
            // 遥测不能影响业务流程。
        }
    }

    /// <summary>观察到的未处理异常优先落盘，再尝试发送。</summary>
    public void ReportCrash(Exception? ex, string source, string scenario, string? message = null, bool includeForensics = true)
    {
        try
        {
            if (!CanReport(requireConnection: false) || !_settings.ReportCrashes) return;
            var now = DateTimeOffset.Now;
            var details = ex != null ? TelemetryException.Capture(ex) : null;
            var global = source is "unhandled" or "dispatcher";
            if (global && details != null)
            {
                if (!details.IncludeInGlobalCrashReport)
                {
                    if (source == "unhandled") RememberObservedCrash(now);
                    return;
                }
                lock (_capturedExceptions)
                {
                    if (_capturedExceptions.TryGetValue(details.Cause, out _)) return;
                    _capturedExceptions.Add(details.Cause, new object());
                }
            }

            var payload = BuildPayload(details, scenario, "fatal", source, null, message ??
                (ex == null ? "ClassIsland 进程异常退出" : null), ex);
            payload.OccurredAt = now;
            payload.Context!["sessionId"] = _sessionId;
            var task = Task.Run(() => SendCrashAsync(payload, includeForensics, global));
            if (global) task.Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // 异常钩子不能改变宿主原有处理流程。
        }
    }

    private void AddForensics(EventPayload payload, DateTimeOffset from, DateTimeOffset until, int processId,
        CrashForensics.Evidence? evidence = null)
    {
        try
        {
            evidence ??= CrashForensics.Collect(from, until, processId);
            payload.EventLog = Limit(Sanitize(evidence?.EventLog), 9000);
            if (evidence?.Dumps is { } dumps) payload.Context!["crashDumps"] = Limit(Sanitize(dumps), 300)!;
            payload.LogTail = Limit(Sanitize(CrashForensics.ReadLogTail(_configDirectory, from, until)), 12000);
        }
        catch
        {
            // 附件读取失败时仍可上报异常本身。
        }
    }

    private async Task SendCrashAsync(EventPayload payload, bool collectForensics = false, bool remember = false)
    {
        if (payload.EventId is not { } eventId || !_activeCrashReports.TryAdd(eventId, 0)) return;
        try
        {
            var occurred = payload.OccurredAt ?? DateTimeOffset.Now;
            var spoolPath = SpoolCrash(payload);
            if (remember && spoolPath != null) RememberObservedCrash(occurred);
            if (collectForensics && _settings.IncludeLogTail)
            {
                AddForensics(payload, occurred.AddMinutes(-2), occurred, Environment.ProcessId);
                spoolPath = SpoolCrash(payload) ?? spoolPath;
            }
            if (_client?.State == TelemetryConnectionState.Connected)
            {
                var ok = await _client.TrySendNowAsync(new TelemetryFrame
                {
                    Type = "crash",
                    Id = NextFrameId(),
                    Token = _settings.Token,
                    Data = payload
                }, TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);

                if (ok && spoolPath != null) TryDelete(spoolPath);
                if (ok && spoolPath == null && remember) RememberObservedCrash(occurred);
            }
        }
        catch
        {
            // 保留 spool 文件，下次连接时补传。
        }
        finally
        {
            _activeCrashReports.TryRemove(eventId, out _);
        }
    }

    private void OnLoggerError(string message, Exception? exception)
    {
        if (_reportingFromLogger) return;
        if (message.Contains("[Telemetry]", StringComparison.Ordinal)) return;

        _reportingFromLogger = true;
        try
        {
            ReportMessage(message, "插件日志", exception, "error", "logger");
        }
        finally
        {
            _reportingFromLogger = false;
        }
    }

    public bool SendTestEvent()
    {
        if (!CanReport())
        {
            SetStatus(_client == null ? "未启用" : "未连接，无法发送测试事件");
            return false;
        }

        Enqueue(new EventPayload
        {
            EventId = Guid.NewGuid().ToString("N"),
            Severity = "warning",
            Scenario = "遥测测试",
            Message = "这是一条来自 AIIsland 设置页的测试事件，收到说明链路正常。",
            ExceptionType = "Telemetry.SelfTest",
            Source = "manual",
            OccurredAt = DateTimeOffset.Now,
            PluginVersion = _pluginVersion,
            CiVersion = _ciVersion,
            Os = _osName,
            Context = new Dictionary<string, string> { ["session"] = _sessionId[..8] }
        });

        SetStatus("已发送测试事件");
        return true;
    }

    private bool CanReport(bool requireConnection = true)
    {
        if (!_settings.Enabled || !_settings.HasEndpoint) return false;
        if (!requireConnection) return true;
        return _client?.State == TelemetryConnectionState.Connected;
    }

    /// <summary>同一操作的同一种异常五分钟内只上报一次。</summary>
    private bool ShouldReport(EventPayload payload)
    {
        var origin = payload.Context?.GetValueOrDefault("originFrame");
        var plugin = payload.Context?.GetValueOrDefault("pluginFrame");
        var key = $"{payload.Source}|{payload.Scenario}|{payload.ExceptionType}|{origin}|{plugin}|{payload.Message}";
        var now = Environment.TickCount64;
        lock (_recentReports)
        {
            if (_recentReports.TryGetValue(key, out var last) && now - last < 300_000) return false;
            if (_recentReports.Count >= 400)
            {
                foreach (var expired in _recentReports.Where(item => now - item.Value >= 300_000).Select(item => item.Key).ToArray())
                    _recentReports.Remove(expired);
                if (_recentReports.Count >= 400) return false;
            }
            _recentReports[key] = now;
            return true;
        }
    }

    private EventPayload BuildPayload(TelemetryException? details, string scenario, string severity, string source,
        IReadOnlyDictionary<string, string>? context, string? message = null, Exception? outer = null)
    {
        var cause = details?.Cause;
        var attribution = details?.Attribution ?? "unknown";
        var merged = new Dictionary<string, string>();
        if (context != null)
        {
            foreach (var (key, value) in context.Take(20))
                merged[Trim(Sanitize(key), 100)] = Trim(Sanitize(value), 300);
        }
        merged["attribution"] = (source is "logger" or "handled") && (attribution is "unknown" or "external")
            ? "aiisland-reported" : attribution;
        if (details?.OriginFrame is { } origin) merged["originFrame"] = Trim(origin, 300);
        if (details?.PluginFrame is { } plugin) merged["pluginFrame"] = Trim(plugin, 300);
        if (cause != null && outer != null && !ReferenceEquals(cause, outer))
        {
            merged["wrapperType"] = outer.GetType().FullName ?? outer.GetType().Name;
            merged["innerType"] = cause.GetType().FullName ?? cause.GetType().Name;
            merged["innerMessage"] = Trim(Sanitize(cause.Message), 300);
        }

        var rawMessage = message ?? cause?.Message;
        var httpStatus = outer is HttpRequestException { StatusCode: { } status }
            ? ((int)status).ToString(CultureInfo.InvariantCulture)
            : HttpStatusPattern.Match(rawMessage ?? "").Groups["status"].Value;
        if (httpStatus.Length > 0)
        {
            merged["failureCategory"] = "http";
            merged["httpStatus"] = httpStatus;
        }
        else if (cause is TimeoutException) merged["failureCategory"] = "timeout";
        else if (outer is HttpRequestException || cause is System.Net.Sockets.SocketException)
            merged["failureCategory"] = "network";
        else if (cause is IOException && (cause.HResult == unchecked((int)0x80070070) ||
                                         cause.HResult == unchecked((int)0x80070027)))
            merged["failureCategory"] = "disk-full";

        return new EventPayload
        {
            EventId = Guid.NewGuid().ToString("N"),
            Severity = severity,
            Scenario = Trim(Sanitize(scenario), 200),
            Message = Trim(Sanitize(rawMessage), 1500),
            ExceptionType = cause?.GetType().FullName,
            StackTrace = Limit(Sanitize(details?.StackTrace), 12000),
            Source = source,
            OccurredAt = DateTimeOffset.Now,
            PluginVersion = _pluginVersion,
            CiVersion = _ciVersion,
            Os = _osName,
            Context = merged
        };
    }

    private void Enqueue(EventPayload payload)
    {
        _client?.Enqueue(new TelemetryFrame
        {
            Type = "error",
            Id = NextFrameId(),
            Data = payload
        });
    }

    // ================= 崩溃现场 =================

    private async Task ReportPreviousSessionCrashAsync(SessionMarker previous)
    {
        try
        {
            if (!_settings.ReportCrashes || !_settings.IncludeLogTail ||
                !CanReport(requireConnection: false) || previous.LastHeartbeat < previous.StartedAt)
                return;

            using var process = Process.GetCurrentProcess();
            var (from, until) = CrashForensics.RecoveryWindow(previous.StartedAt, previous.LastHeartbeat, process.StartTime);
            var evidence = CrashForensics.Collect(from, until, previous.ProcessId);
            if (evidence == null || (previous.ObservedCrashAt is { } observed &&
                    (evidence.OccurredAt - observed).Duration() <= TimeSpan.FromSeconds(15)))
                return;

            var (origin, pluginFrame) = TelemetryException.FindOrigin(evidence.EventLog);
            if (origin != null && pluginFrame == null && evidence.EventLog?.Contains("DllNotFoundException", StringComparison.Ordinal) != true)
                return;
            var payload = BuildPayload(null, "系统确认进程崩溃", "fatal", "windows-crash", new Dictionary<string, string>
            {
                ["sessionId"] = previous.SessionId
            }, "Windows 记录到上次 ClassIsland 进程崩溃");
            payload.ExceptionType = "ClassIsland.WindowsCrash";
            payload.OccurredAt = evidence.OccurredAt;
            payload.PluginVersion = previous.PluginVersion ?? _pluginVersion;
            if (evidence.EventLog != null)
            {
                var frames = evidence.EventLog.Split('\n').Where(line =>
                    line.TrimStart().StartsWith("at ", StringComparison.Ordinal) ||
                    line.TrimStart().StartsWith("在 ", StringComparison.Ordinal));
                payload.StackTrace = Limit(Sanitize(string.Join('\n', frames)), 12000);
            }
            payload.Context!["attribution"] = TelemetryException.Attribute(origin, pluginFrame);
            if (origin != null) payload.Context["originFrame"] = Trim(origin, 300);
            if (pluginFrame != null) payload.Context["pluginFrame"] = Trim(pluginFrame, 300);
            AddForensics(payload, from, until, previous.ProcessId, evidence);
            if (_settings.ReportCrashes && _settings.IncludeLogTail && CanReport(requireConnection: false))
                await SendCrashAsync(payload).ConfigureAwait(false);
        }
        catch
        {
            // 启动补报失败不影响宿主启动。
        }
    }

    private string? SpoolCrash(EventPayload payload) => SpoolEvent(payload, "crash", "crash");

    private string? SpoolEvent(EventPayload payload, string prefix, string type)
    {
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(_spoolFolder);
            var path = Path.Combine(_spoolFolder,
                $"{prefix}-{payload.OccurredAt:yyyyMMdd-HHmmss}-{payload.EventId}.json");
            var entry = new SpoolEntry { Type = type, Data = payload };
            temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, TelemetryJson.Options));
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (temporary != null) TryDelete(temporary);
        }
    }

    private Task FlushCrashSpoolAsync() => FlushSpoolAsync("crash", "crash", 20);

    private async Task FlushAgentSpoolAsync()
    {
        if (!_agentSpoolGate.Wait(0)) return;
        try { await FlushSpoolAsync("agent", "error", 100).ConfigureAwait(false); }
        finally { _agentSpoolGate.Release(); }
    }

    private async Task FlushSpoolAsync(string prefix, string type, int batchSize)
    {
        try
        {
            if (!Directory.Exists(_spoolFolder)) return;

            var files = Directory.EnumerateFiles(_spoolFolder, $"{prefix}-*.json");
            foreach (var file in (type == "crash" ? files.OrderByDescending(f => f) : files.OrderBy(f => f)).Take(batchSize))
            {
                var client = _client;
                if (!CanReport(requireConnection: false) || client?.State != TelemetryConnectionState.Connected) return;

                SpoolEntry? entry = null;
                try
                {
                    entry = JsonSerializer.Deserialize<SpoolEntry>(File.ReadAllText(file), TelemetryJson.Options);
                }
                catch
                {
                    TryDelete(file);
                    continue;
                }

                if (entry?.Data == null)
                {
                    TryDelete(file);
                    continue;
                }

                if ((entry.Data.EventId is { } eventId && _activeCrashReports.ContainsKey(eventId)) || !File.Exists(file))
                    continue;
                if (prefix == "agent") RemoveDisabledAutomaticConversation(entry.Data);
                var ok = await client.TrySendNowAsync(new TelemetryFrame
                {
                    Type = type,
                    Id = NextFrameId(),
                    Data = entry.Data
                }, TimeSpan.FromSeconds(3)).ConfigureAwait(false);

                if (ok) TryDelete(file);
                else return;
            }
        }
        catch
        {
            // ignore
        }
    }

    // ================= 标记文件 =================

    private string MarkerPath => Path.Combine(_spoolFolder, MarkerFileName);

    private void RememberObservedCrash(DateTimeOffset time)
    {
        lock (_markerGate)
        {
            _observedCrashAt = time;
            WriteMarker(cleanExit: false);
        }
    }

    private void WriteMarker(bool cleanExit)
    {
        lock (_markerGate)
        {
            if (!_settings.Enabled || !_settings.HasEndpoint || _cleanExit) return;
            _cleanExit = cleanExit;
            try
            {
                Directory.CreateDirectory(_spoolFolder);
                var marker = new SessionMarker
                {
                    SessionId = _sessionId,
                    StartedAt = _startedAt,
                    LastHeartbeat = DateTimeOffset.Now,
                    CleanExit = cleanExit,
                    ProcessId = Environment.ProcessId,
                    ObservedCrashAt = _observedCrashAt,
                    PluginVersion = _pluginVersion
                };
                var json = JsonSerializer.Serialize(marker, TelemetryJson.Options);
                var tmp = $"{MarkerPath}.{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, MarkerPath, overwrite: true);
            }
            catch
            {
                // ignore
            }
        }
    }

    private SessionMarker? ReadMarker()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return null;
            var marker = JsonSerializer.Deserialize<SessionMarker>(File.ReadAllText(MarkerPath), TelemetryJson.Options);
            return marker;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* ignore */ }
    }

    // ================= 异常钩子 =================

    private void HookCrashHandlers()
    {
        if (_hooked) return;
        _hooked = true;

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandled;
        }
        catch (Exception ex)
        {
            Logger.Info($"[Telemetry] 无法挂接 UI 线程异常钩子: {ex.Message}");
        }
    }

    private void UnhookCrashHandlers()
    {
        if (!_hooked) return;
        _hooked = false;

        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandled;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        try
        {
            Dispatcher.UIThread.UnhandledException -= OnDispatcherUnhandled;
        }
        catch
        {
            // ignore
        }
    }

    private void OnAppDomainUnhandled(object? sender, UnhandledExceptionEventArgs e)
    {
        if (!e.IsTerminating) return;
        var exception = e.ExceptionObject as Exception;
        ReportCrash(exception, "unhandled", "未处理异常（进程终止）",
            exception == null ? "进程中出现非托管异常对象" : null);
    }

    private void OnDispatcherUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (!e.Handled) ReportCrash(e.Exception, "dispatcher", "UI 线程未处理异常");
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (!e.Observed) ReportError(e.Exception, "未观察的任务异常", source: "task");
    }

    // ================= 工具 =================

    private void SetStatus(string status)
    {
        if (_statusText == status) return;
        _statusText = status;
        try { StatusChanged?.Invoke(); } catch { /* ignore */ }
    }

    private int UptimeSeconds => (int)Math.Max(0, (DateTimeOffset.UtcNow - _startedAt).TotalSeconds);

    private string NextFrameId() => Interlocked.Increment(ref _frameSeq).ToString("x8");

    private static string ResolvePluginVersion()
    {
        // 此字段沿用 ClassIsland 插件清单的四段数字版本。
        try
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(dir))
            {
                var manifest = Path.Combine(dir, "manifest.yml");
                if (File.Exists(manifest))
                {
                    foreach (var line in File.ReadLines(manifest))
                    {
                        if (!line.StartsWith("version:", StringComparison.OrdinalIgnoreCase)) continue;
                        var value = line["version:".Length..].Trim();
                        if (value.Length > 0) return value;
                    }
                }
            }
        }
        catch
        {
            // 退回程序集版本
        }

        return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";
    }

    private static string? ResolveClassIslandVersion()
    {
        try
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "ClassIsland", StringComparison.OrdinalIgnoreCase))
                ?.GetName().Version?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveOsName()
    {
        var version = Environment.OSVersion.Version;
        var name = version.Build >= 22000 ? "Windows 11" : "Windows 10";
        return $"{name} {version.Major}.{version.Minor}.{version.Build}";
    }

    private static string? ResolveEndpointHost()
    {
        try
        {
            var endpoint = Plugin.GetAISettings()?.Endpoint;
            if (string.IsNullOrWhiteSpace(endpoint)) return null;
            return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Trim(string? value, int max) =>
        Limit(value?.Replace("\r", " ").Replace("\n", " "), max) ?? "";

    private static string? Limit(string? value, int max) =>
        value?.Length > max ? value[..(max - 1)] + "…" : value;

    internal static string? Sanitize(string? value) =>
        string.IsNullOrEmpty(value) ? value : SecretPattern.Replace(value, match => match.Groups["prefix"].Value + "***");

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private sealed class SessionMarker
    {
        public string SessionId { get; set; } = "";
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset LastHeartbeat { get; set; }
        public bool CleanExit { get; set; }
        public int ProcessId { get; set; }
        public DateTimeOffset? ObservedCrashAt { get; set; }
        public string? PluginVersion { get; set; }
    }

    private sealed class SpoolEntry
    {
        public string Type { get; set; } = "crash";
        public EventPayload? Data { get; set; }
    }
}
