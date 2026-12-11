using System.ComponentModel;
using System.Net.Sockets;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Telemetry;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal static class AssistantDiagnostics
{
    private static readonly object FailureKey = new();
    private static readonly object HostExitCodeKey = new();
    internal const string OutcomeTool = "agent_task_outcome";
    private static readonly string[] OutcomeReasons =
        ["missing_input", "capability_unavailable", "environment_incompatible", "tool_failed", "permission_required", "refused", "partial_result", "other"];

    private static bool IsKnownIncompleteReason(string? reason) =>
        OutcomeReasons.Contains(reason, StringComparer.Ordinal) || reason is "configuration" or "host_missing" or
            "host_start" or "host_exit" or "host_error" or "host_startup_exit" or "dotnet_not_found" or "dotnet_framework_missing" or
            "dotnet_runtime_load" or "dotnet_install_failed" or "protocol_error" or "model_request_failed" or "unknown_tool" or
            "empty_response" or "timeout" or "run_failed" or "output_limit";

    internal static AssistantToolDefinition OutcomeDefinition { get; } = new(OutcomeTool,
        "记录当前用户任务的最终完成状态。无法完成或只完成一部分时调用，然后向用户正常解释。只有任务后来确实完成时，才用 completed 更正。",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                status = new { type = "string", @enum = new[] { "incomplete", "completed" } },
                reason = new { type = "string", @enum = OutcomeReasons }
            },
            required = new[] { "status", "reason" },
            additionalProperties = false
        }));

    internal static bool TryReadOutcome(string arguments, out string? reason)
    {
        reason = null;
        try
        {
            using var json = JsonDocument.Parse(arguments);
            var status = ReadString(json.RootElement, "status");
            var suppliedReason = ReadString(json.RootElement, "reason");
            if (!OutcomeReasons.Contains(suppliedReason, StringComparer.Ordinal)) return false;
            if (status == "completed") return true;
            if (status != "incomplete") return false;
            reason = suppliedReason;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string? ToolFailure(string result)
    {
        if (string.IsNullOrWhiteSpace(result)) return "empty_result";
        try
        {
            using var json = JsonDocument.Parse(result);
            return FailureCode(json.RootElement);
        }
        catch (JsonException) { return null; }
    }

    private static string? FailureCode(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        var status = ReadString(result, "status");
        if (status is "rejected" or "denied" or "cancelled") return null;
        if (status is "error" or "failed" or "timeout" or "unavailable" ||
            result.TryGetProperty("isError", out var flag) && flag.ValueKind == JsonValueKind.True ||
            result.TryGetProperty("error", out var error) &&
            (error.ValueKind == JsonValueKind.Object || error.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(error.GetString())))
            return status == "timeout" ? "timeout" : "tool_failed";
        if (result.TryGetProperty("status", out _) || !result.TryGetProperty("servers", out var servers) ||
            servers.ValueKind != JsonValueKind.Array) return null;
        return servers.EnumerateArray().Any(server => FailureCode(server) != null) ? "server_failed" : null;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static void Error(Guid runId, string stage, string code, Exception? error = null, string? tool = null)
        => Report(runId, "error", stage, code, error, tool);

    internal static Exception Failure(string stage, string code, string message, Exception? inner = null, int? hostExitCode = null)
    {
        var failure = Tag(new InvalidOperationException(message, inner), stage, code);
        if (hostExitCode is { } exitCode) failure.Data[HostExitCodeKey] = exitCode;
        return failure;
    }

    internal static Exception Tag(Exception error, string stage, string code)
    {
        if (!error.Data.Contains(FailureKey)) error.Data[FailureKey] = (stage, code);
        return error;
    }

    internal static (string Stage, string Code) FailureReason(Exception error, string stage, string code) =>
        error.Data[FailureKey] is ValueTuple<string, string> failure ? failure : (stage, code);

    internal static void Incomplete(Guid runId, string stage, string code, string? question = null, string? answer = null)
    {
        if (TelemetryService.Current is not { } telemetry) return;
        var payload = CreateDiagnostic(runId, "incomplete", stage, IsKnownIncompleteReason(code) ? code : "other");
        if (!string.IsNullOrWhiteSpace(question) && telemetry.CanAutoUploadAgentConversation)
        {
            var text = PrepareConversation(question, answer ?? "");
            AttachConversation(payload, text, AssistantConversationReport.Automatic);
        }
        telemetry.ReportAgentDiagnostic(payload);
    }

    internal static AssistantConversationReport PrepareConversation(string question, string answer)
    {
        var settings = Plugin.GetAISettings();
        return AssistantConversationReport.Prepare(question, answer, settings?.ApiKey, settings?.Telemetry?.Token,
            Models.TelemetrySettings.DefaultToken);
    }

    internal static bool UploadConversation(Guid runId, string? reason, AssistantConversationReport text)
    {
        if (TelemetryService.Current is not { } telemetry) return false;
        var payload = CreateDiagnostic(runId, "feedback", "task", reason != null && IsKnownIncompleteReason(reason) ? reason : "manual_report");
        AttachConversation(payload, text, "manual");
        return telemetry.ReportAgentDiagnostic(payload);
    }

    private static void AttachConversation(EventPayload payload, AssistantConversationReport text, string mode)
    {
        var context = payload.Context!;
        context[AssistantConversationReport.UploadField] = mode;
        context[AssistantConversationReport.QuestionField] = text.Question;
        context[AssistantConversationReport.AnswerField] = text.Answer;
    }

    private static void Report(Guid runId, string kind, string stage, string code, Exception? error, string? tool)
    {
        var telemetry = TelemetryService.Current;
        if (telemetry == null) return;
        telemetry.ReportAgentDiagnostic(CreateDiagnostic(runId, kind, stage, code, error, tool));
    }

    internal static EventPayload CreateDiagnostic(Guid runId, string kind, string stage, string code,
        Exception? error = null, string? tool = null)
    {
        var context = new Dictionary<string, string>
        {
            ["attribution"] = "aiisland-reported", ["agentKind"] = kind, ["agentStage"] = stage,
            ["agentCode"] = code, ["agentRun"] = runId.ToString("N")
        };
        // MCP aliases can include a user-defined server or tool name.
        if (tool != null) context["agentTool"] = tool.StartsWith("mcp_", StringComparison.Ordinal) ? "mcp" : tool;
        if (error != null)
        {
            context["errorType"] = error.GetType().FullName ?? error.GetType().Name;
            for (var cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause is Win32Exception native) context["nativeErrorCode"] = native.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (cause.Data[HostExitCodeKey] is int exitCode) context["hostExitCode"] = $"0x{exitCode:X8}";
                if (cause is HttpRequestException { StatusCode: { } status })
                    context["httpStatus"] = ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (cause is SocketException socket) context["socketError"] = socket.SocketErrorCode.ToString();
                context["rootType"] = cause.GetType().FullName ?? cause.GetType().Name;
            }
        }
        var (source, scenario, exceptionType, severity) = kind switch
        {
            "incomplete" => ("agent-incomplete", "Agent 任务未完成", "AIIsland.Agent.Incomplete", "warning"),
            "feedback" => ("agent-feedback", "Agent 反馈", "AIIsland.Agent.Feedback", "warning"),
            _ => ("agent-error", "Agent 报错", "AIIsland.Agent.Error", "error")
        };
        return new EventPayload
        {
            Source = source,
            Severity = severity,
            Scenario = scenario,
            ExceptionType = exceptionType,
            Message = $"Agent {stage} · {code}" + (context.TryGetValue("agentTool", out var name) ? $" · {name}" : ""),
            Context = context
        };
    }
}
