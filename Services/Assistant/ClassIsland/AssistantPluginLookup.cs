using System.Text.Json;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Plugin;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal static class AssistantPluginLookup
{
    internal const string Name = "classisland_plugin_lookup";
    private static readonly AssistantToolDefinition Definition = new(Name,
        "按 ID 或显示名查询 ClassIsland 本机插件清单、版本、启用和加载状态、公开主页及可核对的配置目录。支持尚未接入专用工具的插件。只读取清单信息。",
        JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":120}},"required":["query"],"additionalProperties":false}
            """));

    internal static AssistantToolRegistration Registration { get; } = new(Definition, async (call, ct) =>
    {
        using var args = JsonDocument.Parse(call.Arguments);
        var query = args.RootElement.ValueKind == JsonValueKind.Object
            && args.RootElement.TryGetProperty("query", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(query) || query.Length > 120)
            return JsonSerializer.Serialize(new { status = "error", message = "请提供插件 ID 或显示名。" });
        return await Dispatcher.UIThread.InvokeAsync(() =>
            Lookup(IPluginService.LoadedPlugins, Path.Combine(CommonDirectories.AppConfigPath, "Plugins"), query),
            DispatcherPriority.Normal, ct);
    });

    internal static string Lookup(IEnumerable<PluginInfo> plugins, string configRoot, string query)
    {
        var idComparison = StringComparison.OrdinalIgnoreCase;
        var installed = plugins.Where(p => p.IsLocal && p.Manifest != null).ToArray();
        var matches = installed.Where(p => string.Equals(p.Manifest.Id, query, idComparison)).ToArray();
        if (matches.Length == 0) matches = installed.Where(p => string.Equals(p.Manifest.Name, query, idComparison)).ToArray();
        if (matches.Length == 0)
            matches = installed.Where(p => p.Manifest.Id?.Contains(query, idComparison) == true
                || p.Manifest.Name?.Contains(query, idComparison) == true).ToArray();
        return JsonSerializer.Serialize(new
        {
            status = matches.Length == 0 ? "not_found" : matches.Length == 1 ? "matched" : "ambiguous",
            scope = "ClassIsland 当前宿主登记的本机插件",
            count = matches.Length,
            plugins = matches.Take(30).Select(p => new
            {
                id = p.Manifest.Id, name = p.Manifest.Name, version = p.Manifest.Version, author = p.Manifest.Author,
                enabled = p.IsEnabled, load_status = p.LoadStatus.ToString(),
                homepage = PublicHomepage(p.Manifest.Url),
                installation_directory = LocalDirectory(p.PluginFolderPath),
                configuration_directory = ConfigDirectory(configRoot, p.Manifest.Id),
                assistant_tools = AssistantAiIslandSettingsTool.IsAiIsland(p.Manifest.Id) ? [AssistantAiIslandSettingsTool.Name] : (p.Manifest.Id switch
                {
                    PluginIntegrationService.DutyListId => new[] { "duty_get", "duty_set" },
                    PluginIntegrationService.DutyIslandId or PluginIntegrationService.ExtraIslandId => new[] { "duty_get", AssistantPluginRosterTool.Name },
                    PluginIntegrationService.BirthdayIslandId => new[] { AssistantPluginRosterTool.Name },
                    _ => Array.Empty<string>()
                }).Concat([AssistantInstalledPluginConfigTool.Name, AssistantWorkspaceService.PluginConfigOpenTool, AssistantWorkspaceService.PluginConfigEditTool]).ToArray()
            })
        }, AgentWireMessage.Json);
    }

    internal static (string Name, string Directory) ResolveConfigRoot(string id) => Dispatcher.UIThread.Invoke(() =>
    {
        var plugin = IPluginService.LoadedPlugins.SingleOrDefault(p => p.IsLocal &&
            string.Equals(p.Manifest?.Id, id, StringComparison.OrdinalIgnoreCase));
        if (plugin == null || ConfigDirectory(Path.Combine(CommonDirectories.AppConfigPath, "Plugins"), plugin.Manifest.Id) is not { } root)
            throw new WorkspaceException("未找到该插件的已登记配置目录，请先用插件 ID 查询。");
        return (plugin.Manifest.Name, root);
    });

    private static string? PublicHomepage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Path) : null;

    private static string? ConfigDirectory(string root, string? id)
    {
        if (id is null or "" or "." or ".." || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            return null;
        return LocalDirectory(Path.Combine(root, id));
    }

    private static string? LocalDirectory(string? path) => path != null && Path.IsPathFullyQualified(path)
        && !path.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(path) ? path : null;
}
