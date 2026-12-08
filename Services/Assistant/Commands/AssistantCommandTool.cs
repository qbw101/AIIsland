using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// 本机命令工具：任意命令、任意目录。每次执行都要用户确认；
/// 危险命令（删除、注册表、关机等）还要在第二张卡片里再确认一次。
/// </summary>
internal sealed class AssistantCommandTool(
    Func<AssistantApproval, CancellationToken, Task<bool>>? approve,
    Func<Guid, string?> defaultDirectory)
{
    internal const string ToolName = "run_command";

    private static readonly AssistantToolDefinition Definition = new(ToolName,
        "Run a Windows command line on this computer. The command can be any executable or built-in, and may run outside the workspace. "
        + "Every command requires user approval; destructive commands ask for a second confirmation. "
        + "Returns the exit code, duration and combined output.",
        JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "command": {"type": "string", "description": "One Windows command line without line breaks, for example: dotnet build -c Release"},
            "working_directory": {"type": "string", "description": "Absolute directory to run in. Defaults to the session workspace, then the user profile."},
            "purpose": {"type": "string", "description": "What this command checks or produces, shown in the approval card."}
          },
          "required": ["command", "purpose"],
          "additionalProperties": false
        }
        """));

    internal IReadOnlyList<AssistantToolRegistration> Tools(Guid sessionId)
        => [new AssistantToolRegistration(Definition, (call, ct) => ExecuteAsync(call, sessionId, ct))];

    private async Task<string> ExecuteAsync(AssistantToolCall call, Guid sessionId, CancellationToken ct)
    {
        try { return await RunCommandAsync(call, sessionId, ct).ConfigureAwait(false); }
        catch (JsonException) { return Error("命令参数不是有效的 JSON 对象。"); }
        catch (WorkspaceException ex) { return Error(ex.Message); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return Error("命令或工作目录的格式无效。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Error("命令执行未完成，无法访问工作目录或读取进程输出。"); }
    }

    private async Task<string> RunCommandAsync(AssistantToolCall call, Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string command, purpose, directory;
        using (var doc = JsonDocument.Parse(call.Arguments))
        {
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object) throw new WorkspaceException("命令参数应为 JSON 对象。");
            command = Required(args, "command").Trim();
            purpose = Required(args, "purpose").Trim();
            directory = "";
            if (args.TryGetProperty("working_directory", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.String) throw new WorkspaceException("工作目录参数应为字符串。");
                directory = value.GetString()!.Trim();
            }
        }
        if (command.Length == 0 || command.Length > 4000)
            throw new WorkspaceException("请提供 1 到 4000 个字符的命令。");
        if (command.Contains('\r') || command.Contains('\n'))
            throw new WorkspaceException("命令含换行，未执行。请使用单行命令，或将独立步骤分别提交审核。");
        if (command.Contains('\0'))
            throw new WorkspaceException("命令含无效字符，未执行。");
        directory = ResolveDirectory(directory, sessionId);

        var risk = AssistantCommandRisk.Describe(command);
        var impact = risk.Length > 0
            ? "风险：" + risk + "（执行后可能无法撤销）"
            : "预计影响：在当前目录运行该命令，可能修改文件或访问网络";
        var summary = AssistantState.Compact(command, 60);
        var detail = string.Join('\n',
            command.Length <= 300 ? command : command[..300] + "…",
            "目录：" + directory,
            impact,
            string.IsNullOrWhiteSpace(purpose) ? "" : "用途：" + purpose).TrimEnd('\n');

        if (approve == null) throw new WorkspaceException("当前没有可用的命令确认界面，命令未执行。");
        if (!await approve(new AssistantApproval("command", "运行命令 · " + summary, detail, directory) { AfterText = command }, ct)
                .ConfigureAwait(false))
            return Rejected("用户拒绝了这条命令，没有执行。不要重复提交同一命令；先说明要验证什么，再询问用户是否换一种方式。");

        if (risk.Length > 0)
        {
            // 危险命令的第二次确认：标题与按钮都明确写出风险，再按一次才执行。
            var danger = string.Join('\n',
                command.Length <= 300 ? command : command[..300] + "…",
                "风险：" + risk,
                "确认后会立即执行，且无法撤销。").TrimEnd('\n');
            if (!await approve(new AssistantApproval("danger", "再次确认：危险命令", danger, directory) { AfterText = command }, ct)
                    .ConfigureAwait(false))
                return Rejected("用户在二次确认时取消了这条危险命令，命令没有执行。不要重复提交；先说明风险，再询问用户是否改用更安全的做法。");
        }

        ct.ThrowIfCancellationRequested();
        var result = await AssistantCommandRunner.RunAsync(command, directory, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            status = result.Status, exitCode = result.ExitCode, durationMs = result.DurationMs,
            truncated = result.Truncated, output = result.Output
        });
    }

    private string ResolveDirectory(string requested, Guid sessionId)
    {
        var fallback = defaultDirectory(sessionId);
        var directory = string.IsNullOrWhiteSpace(requested) ? fallback : requested;
        if (string.IsNullOrWhiteSpace(directory))
            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(directory))
            throw new WorkspaceException("工作目录必须是绝对路径，例如 C:\\Users\\name\\project。");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(full)) throw new WorkspaceException("工作目录不存在：" + full);
        return full;
    }

    private static string Rejected(string message) => JsonSerializer.Serialize(new { status = "rejected", message });
    private static string Error(string message) => JsonSerializer.Serialize(new { status = "error", message });

    /// <summary>命令结果显示：退出码 + 输出尾部，供「工具过程」折叠区查看。</summary>
    internal static string Describe(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var value) ? value.GetString() ?? "" : "";
            if (status is "rejected" or "error")
                return root.TryGetProperty("message", out var message) ? message.GetString() ?? "命令未完成。" : "命令未完成。";
            var exit = root.TryGetProperty("exitCode", out var code) && code.TryGetInt32(out var number) ? number : -1;
            var output = root.TryGetProperty("output", out var text) ? text.GetString() ?? "" : "";
            var head = status switch
            {
                "ok" => "命令完成，退出码 0。",
                "failed" => $"命令失败，退出码 {exit}。",
                "timeout" => "命令超过 5 分钟，进程树已结束。",
                "cancelled" => "命令已取消，进程树已结束。",
                _ => "命令已结束。"
            };
            if (output.Length == 0) return head;
            return head + "\n" + (output.Length <= 2000 ? output : "…" + output[^2000..]);
        }
        catch (JsonException) { return "命令已结束。"; }
    }

    private static string Required(JsonElement args, string name)
        => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : throw new WorkspaceException($"缺少参数 {name}。");
}
