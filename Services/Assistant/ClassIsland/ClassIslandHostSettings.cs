using System.Reflection;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Shared;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record HostSetting(string Key, string Label, object Value, bool IsLocalFile)
{
    public bool? Enabled => Value as bool?;
}

internal static class ClassIslandHostSettings
{
    private static readonly (string Key, string Label)[] Supported =
    [
        ("IsCountdownEnabled", "主界面倒计时"),
        ("IsSpeechEnabled", "通知语音播报"),
        ("IsNotificationSoundEnabled", "通知提示音"),
        ("IsNotificationEffectEnabled", "通知特效"),
        ("IsNotificationTopmostEnabled", "通知窗口置顶"),
        ("IsExactTimeEnabled", "精确时间"),
        ("IsTimeAutoAdjustEnabled", "自动校准时间"),
        ("IsFallbackModeEnabled", "兼容模式"),
        ("IsAutoBackupEnabled", "自动备份"),
        ("IsPluginsAutoUpdateEnabled", "插件自动更新"),
        ("IsPluginsUpdateNotificationEnabled", "插件更新通知"),
        ("IsAutomationEnabled", "全局自动化"),
        ("Theme", "应用主题"),
        ("Opacity", "背景不透明度")
    ];

    internal static void EnsureEditable()
    {
        if (IAppHost.TryGetService<IManagementService>()?.IsManagementEnabled == true)
            throw new InvalidOperationException("当前 ClassIsland 由集控管理，请通过宿主的授权界面修改。");
    }

    internal static IReadOnlyList<HostSetting> List()
    {
        var (service, settings, save) = Resolve();
        var disk = ClassIslandSettingsFile.ForHost();
        var root = disk.TryRead();
        var overlaysProperty = settings?.GetType().GetProperties()
            .FirstOrDefault(property => string.Equals(property.Name, "SettingsOverlay", StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name, "SettingsOverlays", StringComparison.OrdinalIgnoreCase));
        var overlays = overlaysProperty?.GetValue(settings) as System.Collections.IDictionary;
        var result = new List<HostSetting>();
        foreach (var (key, label) in Supported)
        {
            var type = ValueType(key);
            var live = settings?.GetType().GetProperty(key);
            var local = service == null || save == null || live?.PropertyType != type || live.SetMethod?.IsPublic != true;
            if ((root != null && ClassIslandSettingsFile.IsOverlaid(root, key))
                || (overlays != null && overlays.Keys.Cast<object>().Any(overlayKey =>
                    string.Equals(overlayKey.ToString(), key, StringComparison.OrdinalIgnoreCase)))) continue;
            var persisted = root == null ? null : ClassIslandSettingsFile.ReadValue(root, key, type);
            var current = live?.PropertyType == type ? live.GetValue(settings) : null;
            var value = current ?? persisted;
            if (value == null) continue;
            if (local && persisted == null) continue;
            if (local && current != null && !Equals(current, persisted)) continue;
            result.Add(new(key, label, value, local));
        }
        return result;
    }

    internal static void Set(HostSetting expected, object value)
    {
        EnsureEditable();
        if (List().SingleOrDefault(item => item.Key == expected.Key) != expected)
            throw new InvalidOperationException("设置在确认前已变化，请重新查看。");
        var disk = ClassIslandSettingsFile.ForHost();
        var (service, settings, save) = Resolve();
        var property = settings?.GetType().GetProperty(expected.Key);
        var type = ValueType(expected.Key);
        var canUpdateLive = property?.PropertyType == type && property.SetMethod?.IsPublic == true;
        if (expected.IsLocalFile)
        {
            disk.SetValue(expected.Key, expected.Value, value);
            try
            {
                if (canUpdateLive) property!.SetValue(settings, value);
                if (!Equals(ClassIslandSettingsFile.ReadValue(disk.Read(), expected.Key, type), value))
                    throw new IOException("ClassIsland 后续保存覆盖了该设置，写入未通过核验。");
            }
            catch
            {
                if (canUpdateLive && Equals(property!.GetValue(settings), value))
                    property.SetValue(settings, expected.Value);
                if (Equals(ClassIslandSettingsFile.ReadValue(disk.Read(), expected.Key, type), value))
                    disk.SetValue(expected.Key, value, expected.Value);
                throw;
            }
            return;
        }

        if (!canUpdateLive || save == null)
            throw new InvalidOperationException("ClassIsland 设置服务当前没有可用的公开保存接口。");
        try
        {
            property!.SetValue(settings, value);
            InvokeSave(service!, save, "AIIsland 助手修改 ClassIsland 设置");
            if (!Equals(property.GetValue(settings), value)
                || !Equals(ClassIslandSettingsFile.ReadValue(disk.Read(), expected.Key, type), value))
                throw new IOException("ClassIsland 设置写入后核验失败。");
        }
        catch
        {
            if (Equals(property!.GetValue(settings), value))
            {
                property.SetValue(settings, expected.Value);
                InvokeSave(service!, save, "AIIsland 助手还原未通过核验的设置");
            }
            throw;
        }
    }

    internal static bool TrySave(string note)
    {
        var (service, _, save) = Resolve();
        if (service == null || save == null) return false;
        InvokeSave(service, save, note);
        return true;
    }

    private static (object? Service, object? Settings, MethodInfo? Save) Resolve()
    {
        var type = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("ClassIsland.Services.SettingsService"))
            .FirstOrDefault(candidate => candidate != null);
        var service = type == null ? null : IAppHost.Host?.Services.GetService(type);
        return service == null ? (null, null, null)
            : (service, type!.GetProperty("Settings")?.GetValue(service),
                type.GetMethod("SaveSettings", [typeof(string)]) ?? type.GetMethod("SaveSettings", Type.EmptyTypes));
    }

    private static void InvokeSave(object service, MethodInfo save, string note) =>
        save.Invoke(service, save.GetParameters().Length == 0 ? null : [note]);

    private static Type ValueType(string key) => key switch
    {
        "Theme" => typeof(int),
        "Opacity" => typeof(double),
        _ => typeof(bool)
    };

    internal static object ParseValue(string key, JsonElement value) => key switch
    {
        "Theme" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var theme) && theme is >= 0 and <= 2 => theme,
        "Theme" => throw new InvalidOperationException("应用主题使用 0（跟随系统）、1（明亮）或 2（黑暗）。"),
        "Opacity" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var opacity) && opacity is >= 0 and <= 1 => opacity,
        "Opacity" => throw new InvalidOperationException("背景不透明度使用 0 到 1 的数值。"),
        _ when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        _ => throw new InvalidOperationException("此设置需要布尔值。")
    };

    internal static string DisplayValue(string key, object value) => value switch
    {
        bool enabled => enabled ? "开启" : "关闭",
        int theme when key == "Theme" => theme switch { 0 => "跟随系统", 1 => "明亮", 2 => "黑暗", _ => theme.ToString() },
        double opacity when key == "Opacity" => opacity.ToString("P0"),
        _ => value.ToString() ?? ""
    };

    internal static IReadOnlyDictionary<string, string> ConfigPaths()
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ClassIsland 全局设置"] = Path.Combine(ClassIsland.Core.CommonDirectories.AppRootFolderPath, "Settings.json"),
            ["ClassIsland 档案目录"] = Path.Combine(ClassIsland.Core.CommonDirectories.AppRootFolderPath, "Profiles"),
            ["AIIsland 插件配置目录"] = Plugin.ConfigFolderPath ?? "插件配置目录尚未就绪"
        };
        var profile = Plugin.ProfileService;
        var current = profile?.CurrentProfilePath;
        if (!string.IsNullOrWhiteSpace(current))
            paths["ClassIsland 当前档案"] = Path.IsPathFullyQualified(current)
                ? current : Path.Combine(ClassIsland.Core.CommonDirectories.AppRootFolderPath, "Profiles", current);
        var automation = IAppHost.TryGetService<ClassIsland.Core.Abstractions.Services.IAutomationService>();
        var automationPath = automation?.GetType().GetProperty("CurrentConfigPath")?.GetValue(automation) as string;
        if (!string.IsNullOrWhiteSpace(automationPath)) paths["ClassIsland 当前自动化"] = automationPath;
        if (Plugin.ConfigFolderPath is { } pluginPath)
        {
            paths["AIIsland 旧版 Skill 目录记录"] = Path.Combine(pluginPath, "assistant-skills.json");
            paths["AIIsland Skill 安装目录"] = Plugin.AssistantSkills.InstallDirectory;
            paths["AIIsland MCP 配置"] = Plugin.AssistantMcp.ConfigurationFile;
        }
        return paths;
    }
}
