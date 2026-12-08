using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class AssistantInstalledPluginConfigTool(Func<string, (string Name, string Directory)> resolve,
    Func<AssistantApproval, CancellationToken, Task<bool>> approve)
{
    internal const string Name = "classisland_plugin_config";
    private const int FieldLimit = 80;
    private const int MaxConfigBytes = 4 * 1024 * 1024;
    private static readonly string[] Extensions = [".json", ".jsonc", ".ini", ".yaml", ".yml", ".toml", ".cfg", ".xml"];
    private static readonly string[] SensitiveNames = ["apikey", "accesskey", "token", "password", "passwd", "credential", "secret",
        "cookie", "privatekey", "connectionstring", "密码", "令牌", "密钥"];
    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly AssistantToolDefinition Definition = new(Name,
        "自动从已安装 ClassIsland 插件的实际配置目录查找配置文件，无需切换工作区。list 查文件，read 查看 JSON/JSONC 已有字段，可用 key 缩小范围，set 按 JSON Pointer 修改一个已有的标量字段，需用户确认。请先读取字段，优先使用专用插件操作。",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"plugin_id":{"type":"string","description":"查询核对后的已安装插件精确 ID。"},"operation":{"type":"string","enum":["list","read","set"]},"path":{"type":"string","description":"list 返回的相对配置文件路径。"},"key":{"type":"string","description":"read 可选，set 必填。使用 JSON Pointer，例如 /Display/ShowNames；数组元素例如 /Widgets/0/Enabled。"},"value":{"type":["string","number","boolean","null"],"description":"set 的新值，保持字段原类型。"}},"required":["plugin_id","operation"],"additionalProperties":false}
        """));

    internal AssistantToolRegistration Registration => new(Definition, RunAsync);

    private async Task<string> RunAsync(AssistantToolCall call, CancellationToken ct)
    {
        try
        {
            using var args = JsonDocument.Parse(call.Arguments);
            var root = args.RootElement;
            var id = StringArgument(root, "plugin_id");
            if (AssistantAiIslandSettingsTool.IsAiIsland(id))
                return Wire(new { status = "error", message = "请使用 aiisland_settings 读取和修改 AIIsland 的运行时设置。" });
            var operation = StringArgument(root, "operation");
            if (operation is not ("list" or "read" or "set")) throw new WorkspaceException("请选择 list、read 或 set。");
            ct.ThrowIfCancellationRequested();
            var plugin = resolve(id);
            var result = await Task.Run(() => Prepare(root, id, plugin, operation, ct), ct).ConfigureAwait(false);
            if (result is not Draft draft) return Wire(result);
            var title = $"{plugin.Name} · {draft.Key}";
            var path = draft.Disk.ToAbsolute(draft.Path);
            if (!await approve(new AssistantApproval("file", title, "按键路径保存插件配置中的这一项，部分设置在插件重载后生效。", path)
                { BeforeText = draft.BeforeValue, AfterText = draft.AfterValue }, ct).ConfigureAwait(false))
                return Wire(new { status = "rejected", message = "已取消写入插件设置。" });
            ct.ThrowIfCancellationRequested();
            ClassIslandHostSettings.EnsureEditable();
            if (!string.Equals(plugin.Directory, resolve(id).Directory, StringComparison.OrdinalIgnoreCase))
                throw new WorkspaceException("插件配置目录在确认前发生变化，请重新查询。");
            await Task.Run(() =>
            {
                draft.Disk.Save(draft.Path, draft.Expected, draft.Content, ct);
                if (draft.Disk.Read(draft.Path, CancellationToken.None, maxBytes: MaxConfigBytes)?.Text != draft.Content)
                    throw new WorkspaceException("配置已尝试写入，回读与预览不一致，请重新查看文件。");
            }, ct).ConfigureAwait(false);
            return Wire(new { status = "ok", path = draft.Path, key = draft.Key, message = "插件设置已保存并回读核验。",
                change = new AssistantClassIslandChange(title, "本机配置已更新。根据插件说明核对运行时是否需要重载。",
                    draft.BeforeValue, draft.AfterValue, path) });
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Wire(new { status = "error", message = ex switch
            {
                JsonException => "参数或插件配置无法按 JSON/JSONC 解析。",
                WorkspaceException or InvalidOperationException => ex.Message,
                _ => "无法读取或保存该插件配置。"
            } });
        }
    }

    private sealed record Draft(WorkspaceDisk Disk, string Path, string Key, WorkspaceDisk.FileSnapshot Expected,
        string Content, string BeforeValue, string AfterValue);

    private static object Prepare(JsonElement args, string id, (string Name, string Directory) plugin, string operation, CancellationToken ct)
    {
        var disk = WorkspaceDisk.Open(plugin.Directory);
        if (operation == "list")
        {
            var found = new AssistantWorkspaceService.Workspace(disk).Find(new("", "name", Extensions: Extensions), ct);
            return new { status = "ok", plugin.Name, configuration_directory = plugin.Directory, truncated = found.Truncated,
                files = found.Items.Select(item => new { item.Path, item.SizeBytes, structured = IsJson(item.Path) }),
                message = $"在 {plugin.Name} 配置目录找到 {found.Items.Length} 个配置文件。" };
        }
        var path = WorkspaceDisk.Normalize(StringArgument(args, "path"));
        if (!IsJson(path)) throw new WorkspaceException("自动按字段读取和修改支持 JSON/JSONC。此格式可用插件的设置入口，或用工作区的文本配置工具处理。");
        var key = args.TryGetProperty("key", out _) ? StringArgument(args, "key") : "";
        var parts = ParsePointer(key);
        if (parts.Any(IsSensitive)) throw new WorkspaceException("该字段包含凭据或其他敏感配置，请在插件自己的设置界面查看。");
        var snapshot = disk.Read(path, ct, maxBytes: MaxConfigBytes) ?? throw new WorkspaceException("目标配置文件已不存在。");
        using var config = JsonDocument.Parse(snapshot.Text, JsonOptions);
        var selected = Resolve(config.RootElement, parts);
        if (operation == "read")
        {
            var fields = Fields(selected, key, ct).Take(FieldLimit + 1).ToArray();
            return new { status = "ok", path, fields = fields.Take(FieldLimit), truncated = fields.Length > FieldLimit,
                message = $"已读取 {plugin.Name} 的配置字段。" };
        }
        ClassIslandHostSettings.EnsureEditable();
        EnsureFileWritableHere(id, path);
        if (parts.Length == 0 || !args.TryGetProperty("value", out var value) || !SameScalarKind(selected, value))
            throw new WorkspaceException("请选择已存在的标量字段，保持其原有的布尔、字符串或数字类型。");
        var before = selected.GetRawText();
        var after = value.GetRawText();
        if (value.ValueKind == JsonValueKind.String && (HasPrivateUrlParts(selected.GetString()!) || HasPrivateUrlParts(value.GetString()!)))
            throw new WorkspaceException("此地址可能包含身份信息，请在插件自己的设置中编辑。");
        if (after.Length > 4000) throw new WorkspaceException("单次字段写入最多支持 4000 字符。");
        if (string.Equals(before, after, StringComparison.Ordinal) ||
            selected.ValueKind == JsonValueKind.String && string.Equals(selected.GetString(), value.GetString(), StringComparison.Ordinal))
            return new { status = "unchanged", path, key, message = "该设置已经是目标值。" };
        var content = ReplaceAtPointer(snapshot.Text, parts, after);
        if (Encoding.UTF8.GetByteCount(content) + (snapshot.Bom ? 3 : 0) > MaxConfigBytes)
            throw new WorkspaceException("改动后的配置超过当前工具的读取大小。");
        return new Draft(disk, path, key, snapshot, content, before, after);
    }

    private sealed record ConfigField(string Key, string Type, object? Value, bool Redacted = false);

    private static IEnumerable<ConfigField> Fields(JsonElement item, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (item.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in item.EnumerateObject())
            {
                var path = key + "/" + property.Name.Replace("~", "~0").Replace("/", "~1");
                if (IsSensitive(property.Name)) yield return new(path, "redacted", null, true);
                else foreach (var field in Fields(property.Value, path, ct)) yield return field;
            }
        }
        else if (item.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var child in item.EnumerateArray())
            {
                foreach (var field in Fields(child, key + "/" + index.ToString(CultureInfo.InvariantCulture), ct)) yield return field;
                index++;
            }
        }
        else
        {
            object value = item.ValueKind == JsonValueKind.String ? SafeValue(item.GetString()!) : item.Clone();
            var type = item.ValueKind is JsonValueKind.True or JsonValueKind.False ? "boolean" : item.ValueKind.ToString().ToLowerInvariant();
            yield return new(key, type, value);
        }
    }

    private static JsonElement Resolve(JsonElement node, string[] parts)
    {
        foreach (var segment in parts)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                var matches = node.EnumerateObject().Where(property => property.NameEquals(segment)).Take(2).ToArray();
                if (matches.Length == 1) { node = matches[0].Value; continue; }
            }
            if (node.ValueKind == JsonValueKind.Array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < node.GetArrayLength() && segment == index.ToString(CultureInfo.InvariantCulture))
            { node = node[index]; continue; }
            throw new WorkspaceException("指定字段不存在或键名重复，请重新读取配置字段。");
        }
        return node;
    }

    private static string ReplaceAtPointer(string text, string[] parts, string replacement)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        reader.Read();
        var (start, end) = Locate(ref reader, parts, 0);
        return string.Concat(Encoding.UTF8.GetString(bytes.AsSpan(0, start)), replacement, Encoding.UTF8.GetString(bytes.AsSpan(end)));
    }

    private static (int Start, int End) Locate(ref Utf8JsonReader reader, string[] parts, int depth)
    {
        if (depth == parts.Length)
        {
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            return (start, (int)reader.BytesConsumed);
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var matched = reader.ValueTextEquals(parts[depth]);
                reader.Read();
                if (matched) return Locate(ref reader, parts, depth + 1);
                reader.Skip();
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            var index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (parts[depth] == index.ToString(CultureInfo.InvariantCulture)) return Locate(ref reader, parts, depth + 1);
                reader.Skip();
                index++;
            }
        }
        throw new WorkspaceException("无法定位需要修改的配置字段。");
    }

    private static string[] ParsePointer(string key)
    {
        if (key.Length == 0) return [];
        if (key[0] != '/' || Regex.IsMatch(key, "~(?![01])")) throw new WorkspaceException("字段路径应使用 JSON Pointer，例如 /Display/ShowNames。");
        return key[1..].Split('/').Select(part => part.Replace("~1", "/").Replace("~0", "~")).ToArray();
    }

    private static bool SameScalarKind(JsonElement before, JsonElement after) => before.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => after.ValueKind is JsonValueKind.True or JsonValueKind.False,
        JsonValueKind.String or JsonValueKind.Null => before.ValueKind == after.ValueKind,
        JsonValueKind.Number => after.ValueKind == JsonValueKind.Number && (!before.TryGetInt64(out _) || after.TryGetInt64(out _)),
        _ => false
    };

    private static bool IsSensitive(string key)
    {
        var name = string.Concat(key.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return name is "key" or "authorization" || SensitiveNames.Any(value => name.Contains(value, StringComparison.Ordinal));
    }

    private static string SafeValue(string text)
    {
        if (HasPrivateUrlParts(text))
            return new Uri(text).GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return text.Length <= 240 ? text : text[..240] + "…";
    }

    private static bool HasPrivateUrlParts(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0);

    private static bool IsJson(string path) => Path.GetExtension(path).ToLowerInvariant() is ".json" or ".jsonc";

    private static void EnsureFileWritableHere(string id, string path)
    {
        var nativeFile = id.ToLowerInvariant() switch
        {
            PluginIntegrationService.DutyIslandId => "Config.json",
            PluginIntegrationService.ExtraIslandId => "Persisted/OnDuty.json",
            PluginIntegrationService.DutyListId => "duty.json",
            "pikaboo0.birthdayisland" => "birthdays.json",
            _ => null
        };
        if (string.Equals(path, nativeFile, StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceException("此文件由插件的运行时服务维护，请使用名单专用工具或插件自己的设置入口修改。");
    }

    private static string StringArgument(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: > 0 and <= 1024 } text)
            throw new WorkspaceException($"请填写有效的 {name}。");
        return text;
    }
    private static string Wire<T>(T value) => JsonSerializer.Serialize(value, AgentWireMessage.Json);
}
