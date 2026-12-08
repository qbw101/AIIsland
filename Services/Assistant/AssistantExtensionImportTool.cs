using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record ExtensionImportNotice(string Title, string Message, bool IsMcp = false, bool Failed = false);

internal sealed class AssistantExtensionImportTool(AssistantSkillCatalog skills, AssistantMcpService mcp,
    Func<AssistantApproval, CancellationToken, Task<bool>> approve,
    Func<ExtensionImportNotice, CancellationToken, Task>? showNotice = null,
    Func<McpServerSettings, bool, CancellationToken, Task<McpTokenDecision>>? promptToken = null)
{
    internal const string Name = "extension_import";
    internal const string QuickPrompt = """
        请用 AIIsland 的导入工具安装并测试下面的 MCP 或资源型 Skill。把 Skill 文件夹复制到 AIIsland 的 Skill 目录，把 MCP 配置保存到 AIIsland 的 MCP 目录。如果我提供了包含启动程序的 MCP 文件夹，也请安装该文件夹。完成后告诉我保存位置和测试结果。远程 MCP 如需 Token，请由导入工具打开本机输入框。

        MCP 配置或本机 Skill 路径：
        """;

    internal AssistantToolRegistration Registration => new(new(Name,
        "在用户要求时，将 MCP 配置或本机资源型 Skill 文件夹安装到 AIIsland 配置目录，并报告测试结果。每次导入一项。",
        JsonSerializer.SerializeToElement(new
        {
            type = "object", additionalProperties = false, required = new[] { "kind" },
            properties = new
            {
                kind = new { type = "string", @enum = new[] { "mcp", "skill" } },
                path = new { type = "string", description = "Skill 目录或 SKILL.md 的本机绝对路径。" },
                name = new { type = "string", description = "MCP 服务名称。" },
                transport = new { type = "string", @enum = new[] { "stdio", "streamable_http" } },
                address = new { type = "string", description = "stdio 程序绝对路径，或 Streamable HTTP 服务端点。" },
                package_directory = new { type = "string", description = "可选。包含 stdio 启动程序的 MCP 文件夹绝对路径，填写后整个文件夹会复制到 AIIsland。" },
                arguments = new { type = "array", items = new { type = "string" }, description = "本机程序的启动参数，每项一个。" },
                bearer_environment = new { type = "string", description = "可选。已有 Bearer 环境变量名。Token 通过本机输入框填写。" },
                timeout_seconds = new { type = "integer", minimum = 1, maximum = 180 }
            }
        })), ExecuteAsync);

    private async Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        (string Payload, ExtensionImportNotice? Notice) result;
        var title = "导入扩展失败";
        var isMcp = false;
        try
        {
            using var document = JsonDocument.Parse(call.Arguments);
            var args = document.RootElement;
            var kind = McpConnection.String(args, "kind");
            isMcp = kind == "mcp";
            title = kind switch { "mcp" => "导入 MCP 失败", "skill" => "安装 Skill 失败", _ => title };
            result = kind switch
            {
                "skill" => await ImportSkillAsync(RequireString(args, "path"), ct).ConfigureAwait(false),
                "mcp" => await ImportMcpAsync(ReadMcpSettings(args), McpConnection.String(args, "package_directory"), ct).ConfigureAwait(false),
                _ => Error(title, "请选择 MCP 或 Skill。")
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        {
            result = Error(title, ex is JsonException ? "导入配置格式无效。" : ex.Message, isMcp);
        }
        if (result.Notice != null && showNotice != null)
        {
            try { await showNotice(result.Notice, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { Logger.Warn($"扩展导入通知显示失败：{ex.GetType().Name}"); }
        }
        return result.Payload;
    }

    private async Task<(string, ExtensionImportNotice?)> ImportSkillAsync(string path, CancellationToken ct)
    {
        var directory = AssistantSkillCatalog.ImportDirectory(path);
        if (!await approve(new AssistantApproval("extension", "安装并测试 Skill", $"将 Skill 文件夹复制到 {skills.InstallDirectory}", directory), ct).ConfigureAwait(false))
            return (Result(new { status = "declined", message = "已拒绝导入 Skill。" }), null);
        var imported = skills.ImportAndTest(directory, ct);
        return (Result(new { status = "passed", directory = skills.InstallDirectory,
                skills = imported.Select(skill => new { skill.Name, skill.Description, installed_path = skill.Directory }) }),
            new("Skill 安装和测试通过", string.Join("\n\n", imported.Select(skill => $"{skill.Name}\n{skill.Directory}"))));
    }

    private async Task<(string, ExtensionImportNotice?)> ImportMcpAsync(McpServerSettings settings, string? packageDirectory, CancellationToken ct)
    {
        var target = settings.Transport == McpTransport.Stdio ? "启动本机程序测试连接。" : "向此 MCP 端点发起连接测试。";
        var detail = new AssistantApproval("extension", $"导入并测试 MCP · {settings.Name}", $"{target}配置将保存到 {mcp.ConfigurationFile}", settings.Address)
        {
            AfterText = Result(new { settings.Name, transport = settings.Transport.ToString(), settings.Address,
                settings.Arguments, package_directory = packageDirectory, configuration_file = mcp.ConfigurationFile,
                bearer_environment = settings.BearerEnvironment, timeout_seconds = settings.TimeoutSeconds })
        };
        if (!await approve(detail, ct).ConfigureAwait(false))
            return (Result(new { status = "declined", message = "已拒绝导入 MCP。" }), null);

        string? token = null;
        if (settings.Transport == McpTransport.StreamableHttp && promptToken != null)
        {
            var required = settings.BearerEnvironment.Length > 0 && !mcp.HasImportToken(settings);
            var decision = await promptToken(settings, required, ct).ConfigureAwait(false);
            if (!decision.Confirmed) return (Result(new { status = "declined", message = "已取消导入 MCP。" }), null);
            token = decision.Token;
        }
        var imported = await mcp.ImportAndTestAsync(settings, ct, packageDirectory, token).ConfigureAwait(false);
        var test = imported.Test;
        var installedPackage = mcp.PackageDirectory(test.Settings.Id);
        var passed = test.Status == McpStatus.Connected;
        var payload = Result(new
        {
            status = passed ? "passed" : "test_failed",
            saved = true, added = imported.Added, enabled = test.Settings.Enabled,
            configuration_file = mcp.ConfigurationFile,
            installed_package = test.Settings.Transport == McpTransport.Stdio && AssistantExtensionFiles.IsWithin(installedPackage, test.Settings.Address)
                ? installedPackage : null,
            name = test.Settings.Name, test.Version, test.HasResources,
            tools = test.Tools.Select(tool => new { tool.Name, tool.ReadOnly }),
            message = test.Message ?? "握手和工具发现通过。可在扩展管理窗口管理连接和工具。",
            token_settings = passed || settings.Transport != McpTransport.StreamableHttp ? null : "扩展管理 → MCP → 设置 Token"
        });
        var status = passed ? $"发现 {test.Tools.Count} 个工具。" : test.Message ?? "请检查服务连接。";
        var location = imported.Added ? "配置已保存到" : "已使用现有配置";
        return (payload, new(passed ? "MCP 连接测试通过" : "MCP 连接测试失败",
            $"{test.Settings.Name}\n\n{status}\n\n{location}\n{mcp.ConfigurationFile}", IsMcp: true, Failed: !passed));
    }

    private static McpServerSettings ReadMcpSettings(JsonElement args)
    {
        var transport = RequireString(args, "transport") switch
        {
            "stdio" => McpTransport.Stdio,
            "streamable_http" => McpTransport.StreamableHttp,
            _ => throw new InvalidOperationException("MCP 传输方式应为 stdio 或 streamable_http。")
        };
        var arguments = args.TryGetProperty("arguments", out var list) ? list.Deserialize<string[]>() ?? [] : [];
        if (arguments.Any(arg => arg == null || arg.Contains('\0'))) throw new InvalidOperationException("启动参数必须是普通字符串。");
        var timeout = 30;
        if (args.TryGetProperty("timeout_seconds", out var value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out timeout)))
            throw new InvalidOperationException("超时秒数必须是整数。");
        return AssistantMcpService.Normalize(McpServerSettings.New() with
        {
            Name = RequireString(args, "name"), Transport = transport, Address = RequireString(args, "address"), Arguments = arguments,
            BearerEnvironment = McpConnection.String(args, "bearer_environment") ?? "",
            TimeoutSeconds = timeout
        });
    }

    private static string RequireString(JsonElement args, string key) => McpConnection.String(args, key) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"缺少导入配置字段 {key}。");

    private static (string, ExtensionImportNotice) Error(string title, string message, bool isMcp = false) =>
        (Result(new { status = "error", message }), new(title, message, isMcp, Failed: true));
    private static string Result<T>(T payload) => JsonSerializer.Serialize(payload, AgentWireMessage.Json);
}
