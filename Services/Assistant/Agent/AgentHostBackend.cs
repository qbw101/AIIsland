using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

public delegate Task<AssistantModelResponse> AssistantModelCaller(AssistantModelRequest request, Action<AssistantAgentEvent> emit, CancellationToken ct);
public delegate Task<string> AssistantToolExecutor(AssistantToolCall call, CancellationToken ct);
public sealed record AssistantRunTransport(AssistantModelCaller Model, AssistantToolExecutor Tool)
{
    internal IReadOnlyList<AssistantToolRegistration>? RegisteredTools { get; init; }
}

/// <summary>One isolated Harness worker per run; only committed framework state is restored.</summary>
public sealed class AgentHostBackend : IAssistantAgentBackend
{
    private const string MissingRuntime = "找不到 AgentHost 需要的独立 .NET 运行时。请安装适合系统架构的 .NET 8 Runtime，并重启 ClassIsland。";
    private readonly Func<Guid, AssistantRunTransport> _createTransport;
    private readonly string? _hostPath;
    private readonly TimeSpan? _timeout;

    public AgentHostBackend(Func<Guid, AssistantRunTransport> createTransport, string? hostPath = null,
        TimeSpan? timeout = null)
    {
        _createTransport = createTransport;
        _hostPath = hostPath;
        _timeout = timeout;
    }

    /// <summary>兼容不关心会话 ID 的调用方与测试。</summary>
    public AgentHostBackend(Func<AssistantRunTransport> createTransport, string? hostPath = null,
        TimeSpan? timeout = null) : this(_ => createTransport(), hostPath, timeout) { }

    // Prompt revisions do not invalidate serialized conversation state.
    public string Id => $"harness-1.28.0-wire{AgentWireMessage.Version}";

    private static string DefaultHostPath => Path.Combine(Path.GetDirectoryName(typeof(AgentHostBackend).Assembly.Location)!,
        "AgentHost", "AIIsland.AgentHost.dll");

    internal static async Task<string?> CheckStartupAsync(CancellationToken ct)
    {
        var runId = Guid.NewGuid();
        const string reply = "AIIsland AgentHost ready";
        var backend = new AgentHostBackend(static () => new(
            static (_, _, _) => Task.FromResult(new AssistantModelResponse(reply, [])),
            static (_, _) => throw new InvalidOperationException("本地启动检测不使用工具。")), timeout: TimeSpan.FromSeconds(20));
        try
        {
            var result = await backend.RunAsync(new(Guid.NewGuid(), runId, "Startup check", null, "", []), _ => { }, ct);
            if (result.Content == reply) return null;
            AssistantDiagnostics.Error(runId, "startup", "unexpected_response");
            return "后端响应异常，请重新安装完整的 AIIsland 插件。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var (_, code) = AssistantDiagnostics.FailureReason(ex, "startup", "startup_failed");
            AssistantDiagnostics.Error(runId, "startup", code, ex);
            Logger.Info($"AgentHost 启动检测失败: {code} ({ex.GetType().Name})");
            return code is "host_missing" or "dotnet_not_found" or "dotnet_framework_missing" or "dotnet_runtime_load" or "host_start" or "host_startup_exit"
                ? ex.Message : "后端未通过启动检测，请重新测试或查看 AIIsland 日志。";
        }
    }

    public async Task<AssistantAgentResult> RunAsync(AssistantAgentRequest request, Action<AssistantAgentEvent> onEvent, CancellationToken ct)
    {
        // Project before the JSONL envelope is serialized: a single large attachment
        // must not consume the whole model window or the worker's protocol budget.
        ct.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(_hostPath ?? DefaultHostPath);
        var bundledHost = _hostPath == null ? AgentHostRuntime.LocateBundled(Path.GetDirectoryName(path)!) : null;
        var executable = bundledHost;
        if (executable == null)
        {
            if (!File.Exists(path) || !File.Exists(Path.ChangeExtension(path, ".runtimeconfig.json"))
                || !File.Exists(Path.ChangeExtension(path, ".deps.json")))
                throw AssistantDiagnostics.Failure("startup", "host_missing", "缺少 AgentHost 后端文件，请重新安装完整的 AIIsland 插件包。");
            executable = AgentHostRuntime.Locate()
                ?? throw AssistantDiagnostics.Failure("startup", "dotnet_not_found", MissingRuntime);
        }
        AssistantRunTransport transport;
        try { transport = _createTransport(request.SessionId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw AssistantDiagnostics.Failure("startup", "configuration", ex.Message, ex); }
        var registry = new AssistantToolRegistry();
        registry.Register(transport.RegisteredTools
            ?? request.Tools.Select(definition => new AssistantToolRegistration(definition, transport.Tool)).ToArray());
        string? incompleteReason = null;
        if (!string.IsNullOrWhiteSpace(request.Instructions))
            registry.Register([new(AssistantDiagnostics.OutcomeDefinition, (call, _) =>
            {
                if (!AssistantDiagnostics.TryReadOutcome(call.Arguments, out var reason))
                    return Task.FromResult("""{"status":"error","message":"请选择工具定义中的状态与原因。"}""");
                incompleteReason = reason;
                return Task.FromResult("""{"status":"recorded"}""");
            })]);
        var documents = new AssistantDocumentContext(Plugin.AssistantContext.ResolveLimit());
        request = documents.Project(request with { Tools = registry.Definitions }, ct, registry);
        if (request.BusinessNow is { } businessNow)
            request = request with { Instructions = AssistantAgentPrompt.Build(request.Tools, businessNow) };
        var allowedImages = (request.History ?? []).SelectMany(m => m.Images ?? [])
            .Concat((request.Attachments ?? []).Where(a => a.IsImage).Select(a => a.ImageReference())).ToHashSet();
        using var deadline = _timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        if (_timeout is { } timeout) deadline!.CancelAfter(timeout);
        var token = deadline?.Token ?? ct;
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(bundledHost ?? path)!
        };
        if (bundledHost == null) start.ArgumentList.Add(path);
        using var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new InvalidOperationException(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        { throw AssistantDiagnostics.Failure("startup", "host_start", "Windows 拒绝启动 AgentHost，请检查插件目录的运行权限。", ex); }
        catch (Exception ex)
        { throw AssistantDiagnostics.Failure("startup", "host_start", "无法启动 AgentHost，请重新安装完整的 AIIsland 插件包，并检查系统的程序运行限制。", ex); }
        // Drain without retaining raw diagnostics, prompts or tool contents.
        var drain = DrainAsync(process.StandardError);
        using var terminate = token.Register(() => Kill(process));
        try
        {
            try { await SendAsync(process, AgentWireMessage.Create("run", request.SessionId, request.RunId, request), token); }
            catch (IOException) when (!token.IsCancellationRequested && process.HasExited)
            { throw StartupExitFailure(process.ExitCode, bundledHost != null); }
            var hello = false;
            var callIds = new HashSet<Guid>();
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                if (line == null)
                {
                    if (hello) throw AssistantDiagnostics.Failure("host", "host_exit", "AgentHost 意外退出，本次结果未写入会话。");
                    // Reading EOF may complete a moment before Windows signals that the process exited.
                    try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromMilliseconds(500), token); }
                    catch (TimeoutException) { }
                    throw StartupExitFailure(process.HasExited ? process.ExitCode : null, bundledHost != null);
                }
                if (line.Length > AgentWireMessage.MaxLineLength) throw new InvalidDataException();
                var packet = JsonSerializer.Deserialize<AgentWireMessage>(line, AgentWireMessage.Json) ?? throw new InvalidDataException();
                if (packet.SessionId != request.SessionId || packet.RunId != request.RunId) throw new InvalidDataException();
                if (!hello)
                {
                    if (packet.Type != "hello" || packet.Read<int>() != AgentWireMessage.Version) throw new InvalidDataException();
                    hello = true; continue;
                }
                switch (packet.Type)
                {
                    case "diagnostic":
                        if (packet.Read<string>() != "history_restore_failed") throw new InvalidDataException();
                        AssistantDiagnostics.Error(request.RunId, "context", "history_restore_failed");
                        break;
                    case "model":
                    {
                        if (packet.CallId == Guid.Empty || !callIds.Add(packet.CallId)) throw new InvalidDataException();
                        var input = packet.Read<AssistantModelRequest>();
                        if (input.Messages.Any(m => (m.Images ?? []).Any(image => m.Role != "user" || !allowedImages.Contains(image))))
                            throw new InvalidDataException("Unknown attachment reference.");
                        // The JSONL envelope is already bounded by MaxLineLength. A smaller
                        // character cap here rejects escaped Chinese history before the
                        // context service gets a chance to compact it against the model window.
                        if (input.Tools.Any(t => !request.Tools.Any(allowed => allowed.Name == t.Name
                                && JsonElement.DeepEquals(allowed.Parameters, t.Parameters)))) throw new InvalidDataException();
                        // Always send the trusted definitions; a child cannot register additional tools.
                        AssistantModelResponse response;
                        try
                        {
                            response = await transport.Model(input with { Tools = request.Tools }, update =>
                            {
                                if (update.Kind == "context_error")
                                    AssistantDiagnostics.Error(request.RunId, "context", "compaction_failed");
                                else onEvent(update);
                            }, token);
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            var code = ex is OperationCanceledException or TimeoutException ? "timeout" : "model_request_failed";
                            AssistantDiagnostics.Tag(ex, "model", code);
                            throw;
                        }
                        if (response.Calls.Any(c => !input.AllowTools || !registry.Contains(c.Name)))
                            throw AssistantDiagnostics.Failure("model", "unknown_tool", "模型请求了本次未开放的工具，本次结果未写入会话。");
                        if (response.Calls.Count == 0 && response.IncompleteReason != null)
                            incompleteReason = response.IncompleteReason;
                        await SendAsync(process, AgentWireMessage.Create("model_result", request.SessionId, request.RunId, response, packet.CallId), token);
                        break;
                    }
                    case "tool":
                    {
                        if (packet.CallId == Guid.Empty || !callIds.Add(packet.CallId)) throw new InvalidDataException();
                        var call = packet.Read<AssistantToolCall>();
                        if (!registry.Contains(call.Name)) throw new InvalidDataException();
                        var target = ExtractTarget(call);
                        var internalOutcome = call.Name == AssistantDiagnostics.OutcomeTool;
                        if (!internalOutcome) onEvent(new("tool", Tool: call.Name, Query: target));
                        string result;
                        Exception? toolException = null;
                        var invalidArguments = AssistantToolArguments.IsInvalid(call.Arguments);
                        if (invalidArguments)
                        {
                            // 参数被截断：不要执行半截写入，直接告诉模型怎么拆小重试。
                            result = AssistantToolArguments.TruncatedMessage;
                        }
                        else
                        {
                            try { result = await registry.ExecuteAsync(call, token); }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                toolException = ex;
                                Logger.Warn($"助手工具 {call.Name} 异常：{ex.GetType().Name}（{ex.TargetSite?.DeclaringType?.FullName}.{ex.TargetSite?.Name}）");
                                result = JsonSerializer.Serialize(new
                                {
                                    status = "error",
                                    message = $"工具调用异常（{ex.GetType().Name}），工具未确认执行结果。请说明原因，写入操作先回读核实。"
                                }, AgentWireMessage.Json);
                            }
                        }
                        var code = invalidArguments ? "invalid_arguments"
                            : toolException != null ? "tool_exception" : AssistantDiagnostics.ToolFailure(result);
                        if (code != null) AssistantDiagnostics.Error(request.RunId, "tool", code, toolException, call.Name);
                        if (!internalOutcome) onEvent(new("tool_result", result, call.Name, target));
                        await SendAsync(process, AgentWireMessage.Create("tool_result", request.SessionId, request.RunId, result, packet.CallId), token);
                        break;
                    }
                    case "result":
                        token.ThrowIfCancellationRequested();
                        var resultPacket = packet.Read<AssistantAgentResult>();
                        if (incompleteReason != null)
                        {
                            onEvent(new("task_incomplete"));
                        }
                        return resultPacket with { IncompleteReason = incompleteReason };
                    case "empty_response":
                        Logger.Info($"助手未返回正文：{packet.Read<string>()}");
                        throw AssistantDiagnostics.Failure("model", "empty_response", "AI 没有返回正文，已保留已生成的内容，可重新生成。");
                    case "error":
                    {
                        var detail = packet.Read<string>();
                        Logger.Info($"AgentHost 错误：{detail}");
                        throw AssistantDiagnostics.Failure("host", "host_error", string.IsNullOrWhiteSpace(detail)
                            ? "AgentHost 处理失败，本次结果未写入会话，请重试或新建会话。"
                            : $"AgentHost 处理失败：{detail}");
                    }
                    default: throw new InvalidDataException();
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw AssistantDiagnostics.Failure("task", "timeout", "助手任务已超过指定时限，已保留已生成的内容。"); }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception ex) when ((ex is InvalidDataException or JsonException or IOException) &&
            AssistantDiagnostics.FailureReason(ex, "", "").Stage.Length == 0)
        { throw AssistantDiagnostics.Failure("host", "protocol_error", "助手后台通信异常，已保留已生成的内容，可重新生成。", ex); }
        finally
        {
            Kill(process);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
    }

    internal static Exception StartupExitFailure(int? exitCode, bool bundled = false) => exitCode switch
    {
        // .NET native host codes are truncated to a byte on Unix.
        unchecked((int)0x80008096) or 150 when !bundled => AssistantDiagnostics.Failure("startup", "dotnet_framework_missing", MissingRuntime, hostExitCode: exitCode),
        unchecked((int)0x80008082) or unchecked((int)0x80008083) or 130 or 131 when !bundled => AssistantDiagnostics.Failure("startup", "dotnet_runtime_load",
            "已找到 dotnet，但运行时组件无法加载。请修复 .NET 运行时安装，或重新安装完整的 AIIsland 插件。", hostExitCode: exitCode),
        _ => AssistantDiagnostics.Failure("startup", "host_startup_exit", "AgentHost 在建立连接前退出，请查看 AIIsland 日志或重新安装插件。", hostExitCode: exitCode)
    };

    private static void Kill(Process process) { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
    private static async Task DrainAsync(StreamReader reader) { var buffer = new char[2048]; while (await reader.ReadAsync(buffer) > 0) { } }

    /// <summary>从工具参数里取展示用的关键词或网址；解析失败只影响显示，不影响调用本身。</summary>
    internal static string ExtractTarget(AssistantToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "";
            foreach (var name in new[] { "query", "url", "file_id", "date", "path", "program", "command", "plan", "name" })
            {
                if (doc.RootElement.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString()?.Trim() ?? "";
                }
            }
        }
        catch (JsonException) { }

        return "";
    }
    private static async Task SendAsync(Process process, AgentWireMessage packet, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(packet, AgentWireMessage.Json);
        if (line.Length > AgentWireMessage.MaxLineLength) throw new InvalidOperationException("本轮内容过大，无法发送给助手后端；请分段读取文件后重试。");
        await process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
    }
}
