using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal static class McpJsonConfiguration
{
    internal const string Template = """
        {
          "mcpServers": {
            "my-mcp": {
              "type": "streamableHttp",
              "url": "<MCP 服务 URL>",
              "timeout": 30000,
              "disabled": true
            }
          }
        }
        """;

    internal sealed record Entry(McpServerSettings Settings, string? PackageDirectory, bool? Enabled);

    internal static IReadOnlyList<Entry> Read(string text, McpServerSettings? original = null)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("请填写以 mcpServers 为顶层字段的 JSON 配置。");

        var entries = servers.EnumerateObject().ToArray();
        if (entries.Length == 0) throw new InvalidOperationException("请在 mcpServers 中填写至少一个服务。");
        if (original != null && entries.Length != 1) throw new InvalidOperationException("编辑已有服务时请只保留一项 MCP 配置。");
        if (entries.Select(entry => entry.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidOperationException("MCP 服务名称重复。");
        return entries.Select(entry => ReadEntry(entry, original)).ToArray();
    }

    private static Entry ReadEntry(JsonProperty entry, McpServerSettings? original)
    {
        try
        {
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("服务配置必须是 JSON 对象。");
            var command = String(value, "command");
            var url = String(value, "url");
            var type = String(value, "type")?.Trim().ToLowerInvariant();
            var transport = type switch
            {
                "stdio" => McpTransport.Stdio,
                "streamablehttp" or "streamable-http" or "streamable_http" or "http" => McpTransport.StreamableHttp,
                null when command != null && url == null => McpTransport.Stdio,
                null when url != null && command == null => McpTransport.StreamableHttp,
                _ => throw new InvalidOperationException("请指定 stdio 或 streamableHttp 传输方式。")
            };
            var address = transport == McpTransport.Stdio ? command : url;
            if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException(transport == McpTransport.Stdio ? "缺少 command。" : "缺少 url。");
            var timeout = original?.TimeoutSeconds ?? 30;
            if (value.TryGetProperty("timeout", out var duration))
            {
                if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out var milliseconds) || milliseconds is < 1_000 or > 180_000)
                    throw new InvalidOperationException("timeout 使用毫秒，范围是 1000 至 180000。");
                timeout = (milliseconds + 999) / 1000;
            }
            bool? enabled = null;
            if (value.TryGetProperty("disabled", out var disabled))
            {
                if (disabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidOperationException("disabled 必须是 true 或 false。");
                enabled = !disabled.GetBoolean();
            }
            var package = String(value, "packageDirectory");
            if (original != null && package != null) throw new InvalidOperationException("重新安装本机包请使用「添加 MCP」。");
            if (package != null && transport != McpTransport.Stdio) throw new InvalidOperationException("只有本机 stdio 服务可配置 packageDirectory。");
            var bearer = String(value, "bearerEnvironment") ?? "";
            if (value.TryGetProperty("headers", out var headers) && headers.ValueKind != JsonValueKind.Null &&
                (headers.ValueKind != JsonValueKind.Object || headers.EnumerateObject().Any()))
                throw new InvalidOperationException("请用 bearerEnvironment 配置凭据环境变量名称。");
            if (value.TryGetProperty("env", out var env) && env.ValueKind != JsonValueKind.Null &&
                (env.ValueKind != JsonValueKind.Object || env.EnumerateObject().Any()))
                throw new InvalidOperationException("请在系统中设置服务需要的环境变量。");
            var args = value.TryGetProperty("args", out var list) ? list.Deserialize<string[]>() ?? [] : [];
            if (args.Any(arg => arg == null || arg.Contains('\0'))) throw new InvalidOperationException("args 必须是字符串数组。");
            var settings = AssistantMcpService.Normalize((original ?? McpServerSettings.New()) with
            {
                Name = entry.Name, Transport = transport, Address = address, Arguments = args,
                BearerEnvironment = bearer, TimeoutSeconds = timeout, Enabled = enabled ?? original?.Enabled ?? false
            });
            return new(settings, package, enabled);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            throw new InvalidOperationException($"{entry.Name} · {ex.Message}", ex);
        }
    }

    internal static string Write(McpServerSettings settings)
    {
        var stdio = settings.Transport == McpTransport.Stdio;
        return JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object> { [settings.Name] = new
            {
                type = stdio ? "stdio" : "streamableHttp", url = stdio ? null : settings.Address,
                command = stdio ? settings.Address : null, args = stdio ? settings.Arguments : null,
                bearerEnvironment = string.IsNullOrEmpty(settings.BearerEnvironment) ? null : settings.BearerEnvironment,
                timeout = settings.TimeoutSeconds * 1000, disabled = !settings.Enabled
            } }
        }, new JsonSerializerOptions
        {
            WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    private static string? String(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new InvalidOperationException($"{name} 必须是字符串。");
    }
}
