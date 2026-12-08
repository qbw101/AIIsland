using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using ClassIsland.Core;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    private static readonly string[] PersonFields = ["Person1", "Person2", "Person3"];

    public IReadOnlyList<DutySlot> DutySlots() => OnUi(() =>
    {
        var (_, config) = DutyListConfigSource();
        var groups = LiveProperty(config, "Groups") as IEnumerable
            ?? throw new InvalidOperationException("DutyList 批次格式不兼容。");
        var result = new List<DutySlot>();
        foreach (var group in groups.Cast<object>())
        {
            if (LiveProperty(group, "Name") is not string name || LiveProperty(group, "DayConfig") is not IDictionary days)
                continue;
            foreach (DictionaryEntry day in days)
            {
                if (day.Key is not int dayNumber || day.Value is not IList slots) continue;
                for (var index = 0; index < slots.Count; index++)
                {
                    if (slots[index] is not { } slot || LiveProperty(slot, "Items") is not IEnumerable items) continue;
                    var projects = items.Cast<object>().Select(item => LiveProperty(item, "Project")).OfType<string>().ToArray();
                    result.Add(new(name, dayNumber, index + 1,
                        FormatDutyTime(LiveProperty(slot, "Start"), LiveProperty(slot, "End")), projects));
                }
            }
        }
        return (IReadOnlyList<DutySlot>)result;
    });

    public DutyEditSnapshot ReadDutyEdit(string group, int day, int slot, string project) => OnUi(() =>
    {
        var (type, config) = DutyListConfigSource();
        var (item, time) = FindLiveDuty(config, group, day, slot, project);
        return new DutyEditSnapshot(group, day, slot, time, project, ReadLivePeople(item),
            type.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes) == null, item);
    });

    public void SaveDutyEdit(DutyEditSnapshot expected, string[] people) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var current = ReadDutyEdit(expected.Group, expected.Day, expected.Slot, expected.Project);
        if (!ReferenceEquals(current.Identity, expected.Identity) || current.Time != expected.Time
            || current.LocalFile != expected.LocalFile || !current.People.SequenceEqual(expected.People))
            throw new InvalidOperationException("值日安排在确认前已变化，请重新预览。");

        var (type, _) = DutyListConfigSource();
        var file = new ClassIslandSettingsFile(Path.Combine(CommonDirectories.AppConfigPath, "Plugins",
            PluginIntegrationService.DutyListId, "duty.json"));
        var item = current.Identity;
        var properties = PersonFields.Select(field => item.GetType().GetProperty(field)).ToArray();
        if (properties.Any(property => property?.PropertyType != typeof(string) || property.SetMethod?.IsPublic != true))
            throw new InvalidOperationException("当前 DutyList 版本不支持修改该值日项目。");
        if (!ReadDiskPeople(FindDiskDuty(file.Read(), expected)).SequenceEqual(expected.People))
            throw new InvalidOperationException("DutyList 磁盘配置与当前名单不同，请先在插件中重新加载。");

        var proposed = PersonFields.Select((_, index) => people.ElementAtOrDefault(index) ?? "").ToArray();
        try
        {
            for (var index = 0; index < properties.Length; index++)
                properties[index]!.SetValue(item, proposed[index]);
            if (current.LocalFile)
            {
                // Observable properties can already have caused a host save. Preserve it if verified.
                if (!ReadDiskPeople(FindDiskDuty(file.Read(), expected)).SequenceEqual(proposed))
                    file.Update(root =>
                    {
                        var entry = FindDiskDuty(root, expected);
                        if (!ReadDiskPeople(entry).SequenceEqual(expected.People))
                            throw new InvalidOperationException("DutyList 本地配置已变化，请重新预览。");
                        for (var index = 0; index < proposed.Length; index++)
                            entry[PropertyName(entry, PersonFields[index])] = proposed[index];
                    }, root => ReadDiskPeople(FindDiskDuty(root, expected)).SequenceEqual(proposed));
            }
            else
            {
                type.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!.Invoke(null, null);
            }
            if (!ReadLivePeople(item).SequenceEqual(proposed)
                || !ReadDiskPeople(FindDiskDuty(file.Read(), expected)).SequenceEqual(proposed))
                throw new IOException("DutyList 值日名单保存后核验失败。");
        }
        catch
        {
            for (var index = 0; index < properties.Length; index++)
                if (Equals(properties[index]!.GetValue(item), proposed[index]))
                    properties[index]!.SetValue(item, expected.People[index]);
            if (!current.LocalFile)
                type.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!.Invoke(null, null);
            throw;
        }
        try { type.GetMethod("TriggerDisplayRefresh", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)?.Invoke(null, null); }
        catch (TargetInvocationException ex) { Logger.Warn($"DutyList 名单已保存，显示刷新失败：{ex.GetType().Name}"); }
        return true;
    });

    private static (Type Type, object Config) DutyListConfigSource()
    {
        var settings = Plugin.SmartClassNotifierInstance?.Settings;
        if (settings == null || !PluginIntegrationService.IsAuthorized(settings, PluginIntegrationService.DutyListId))
            throw new InvalidOperationException("请先在 AIIsland 外部插件设置中授权 DutyList。");
        var type = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("DutyListPlugin.Plugin"))
            .FirstOrDefault(candidate => candidate != null);
        var config = type?.GetProperty("Config", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return config == null ? throw new InvalidOperationException("已授权的 DutyList 尚未加载。") : (type!, config);
    }

    private static (object Item, string Time) FindLiveDuty(object config, string groupName, int day, int slot, string project)
    {
        var groups = LiveProperty(config, "Groups") as IEnumerable
            ?? throw new InvalidOperationException("DutyList 批次格式不兼容。");
        var matches = groups.Cast<object>().Where(group => SameName(LiveProperty(group, "Name") as string, groupName)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("请指定唯一的 DutyList 批次名称。");
        var days = LiveProperty(matches[0], "DayConfig") as IDictionary;
        var slots = days != null && days.Contains(day) ? days[day] as IList : null;
        if (slots == null || slot < 1 || slot > slots.Count || slots[slot - 1] is not { } selected)
            throw new InvalidOperationException("指定的轮换日或时段不存在。");
        var items = LiveProperty(selected, "Items") as IEnumerable
            ?? throw new InvalidOperationException("DutyList 值日项目格式不兼容。");
        var selectedItems = items.Cast<object>().Where(item => SameName(LiveProperty(item, "Project") as string, project)).ToArray();
        if (selectedItems.Length != 1) throw new InvalidOperationException("请指定该时段内唯一的值日项目。");
        return (selectedItems[0], FormatDutyTime(LiveProperty(selected, "Start"), LiveProperty(selected, "End")));
    }

    private static object? LiveProperty(object target, string name) => target.GetType().GetProperty(name)?.GetValue(target);
    private static string[] ReadLivePeople(object item) => PersonFields.Select(field => LiveProperty(item, field) as string ?? "").ToArray();

    internal static JsonObject FindDiskDuty(JsonObject root, DutyEditSnapshot target)
    {
        var groups = FindProperty(root, "Groups") as JsonArray
            ?? throw new InvalidOperationException("DutyList 本地批次格式不兼容。");
        var matches = groups.OfType<JsonObject>().Where(item => SameName(FindProperty(item, "Name")?.GetValue<string>(), target.Group)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("本地值日批次已变化。");
        var days = FindProperty(matches[0], "DayConfig") as JsonObject;
        var slots = days?[target.Day.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonArray;
        if (slots == null || target.Slot < 1 || target.Slot > slots.Count || slots[target.Slot - 1] is not JsonObject slot
            || FindProperty(slot, "Items") is not JsonArray entries
            || FormatDutyTime(FindProperty(slot, "Start"), FindProperty(slot, "End")) != target.Time)
            throw new InvalidOperationException("本地值日时段已变化。");
        var items = entries.OfType<JsonObject>().Where(item => SameName(FindProperty(item, "Project")?.GetValue<string>(), target.Project)).ToArray();
        if (items.Length != 1) throw new InvalidOperationException("本地值日项目已变化。");
        return items[0];
    }

    private static string FormatDutyTime(object? start, object? end) => $"{start}–{end}";
    private static string[] ReadDiskPeople(JsonObject item) =>
        PersonFields.Select(field => FindProperty(item, field)?.GetValue<string>() ?? "").ToArray();
    private static JsonNode? FindProperty(JsonObject item, string name) => item[PropertyName(item, name)];
    private static string PropertyName(JsonObject item, string name) =>
        item.Select(entry => entry.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ?? name;
}
