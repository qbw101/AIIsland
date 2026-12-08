using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClassIsland.Core;
using ClassIsland.Shared;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge : IAssistantPluginRoster
{
    private sealed record RosterSource(string Target, string Label, string Path, object Owner, IList People, Type ItemType,
        Action Save, Func<JsonObject, JsonArray?> ReadPeople, object? ExtraRotation = null, Action? Attach = null,
        Action? Detach = null, Action? Refresh = null, DutyIslandProject? Project = null);

    PluginRosterSnapshot IAssistantPluginRoster.Read(string plugin, string target) => OnUi(() =>
    {
        var source = OpenRoster(plugin, target);
        return new PluginRosterSnapshot(source.Target, source.Label, source.Path, ReadRoster(source, plugin), source,
            FileDigest(source.Path), source.Project);
    });

    void IAssistantPluginRoster.Save(string plugin, PluginRosterSnapshot before, PluginRosterEntry[] after,
        string operation, int index, CancellationToken ct) => OnUi(() =>
    {
        ct.ThrowIfCancellationRequested();
        ClassIslandHostSettings.EnsureEditable();
        var source = OpenRoster(plugin, before.Target);
        var previous = (RosterSource)before.Source;
        if (!ReferenceEquals(source.Owner, previous.Owner) || source.Label != before.Label || source.Path != before.Path
            || source.Project != before.Project || (source.Attach == null && !ReferenceEquals(source.People, previous.People)) ||
            !ReadRoster(source, plugin).SequenceEqual(before.Entries) || FileDigest(source.Path) != before.FileDigest)
            throw new InvalidOperationException("名单或配置已在确认前变化，请重新读取。");
        if (before.FileDigest != null && !ReadPersisted(source, plugin, allowUnassigned: source.Attach != null).SequenceEqual(before.Entries))
            throw new InvalidOperationException("磁盘配置与插件当前名单不同，请先在插件中保存或重新加载后再试。");

        var original = RosterItems(source);
        var rotation = source.ExtraRotation is { } extra ? (int)RProp(extra, "CurrentPeopleIndex")! : 0;
        if (source.ExtraRotation != null && operation != "edit" && original.Where((person, i) => (int)RProp(person, "Index")! != i).Any())
            throw new InvalidOperationException("ExtraIsland 名单的轮换序号不连续，请先在插件中整理序号，再增删或替换名单。");

        var updated = original.ToList();
        if (operation == "add") updated.Add(NewRosterPerson(source.ItemType, after[^1]));
        else if (operation == "remove") updated.RemoveAt(index);
        else if (operation == "replace") updated = after.Select(person => NewRosterPerson(source.ItemType, person)).ToList();

        try
        {
            if (operation == "edit") SetRosterPerson(original[index], after[index]);
            else
            {
                if (source.ExtraRotation is { } data)
                {
                    for (var i = 0; i < updated.Count; i++) SetRProp(updated[i], "Index", i);
                    var next = operation == "remove" && index < rotation ? rotation - 1 : rotation;
                    if ((operation is "remove" or "replace") && rotation >= 0 && rotation < original.Length && next >= updated.Count)
                        next = RProp(data, "IsCycled") is true ? 0 : Math.Max(0, updated.Count - 1);
                    SetRProp(data, "CurrentPeopleIndex", next);
                }
                if (source.ExtraRotation == null && operation == "add") source.People.Add(updated[^1]);
                else if (source.ExtraRotation == null && operation == "remove") source.People.RemoveAt(index);
                else ReplaceItems(source.People, updated);
            }
            source.Attach?.Invoke();
            source.Save();
            if (!ReadRoster(source, plugin).SequenceEqual(after) || !ReadPersisted(source, plugin).SequenceEqual(after))
                throw new IOException("插件名单已尝试保存，磁盘回读与预览不一致。");
            if (source.ExtraRotation is { } currentRotation)
            {
                var root = new ClassIslandSettingsFile(source.Path).Read();
                if (ClassIslandSettingsFile.Find(root, "CurrentPeopleIndex")?.GetValue<int>() != (int)RProp(currentRotation, "CurrentPeopleIndex")!)
                    throw new IOException("ExtraIsland 轮换位置回读失败。");
            }
        }
        catch
        {
            if (operation == "edit") SetRosterPerson(original[index], before.Entries[index]);
            else
            {
                if (source.ExtraRotation is { } data)
                {
                    for (var i = 0; i < original.Length; i++) SetRProp(original[i], "Index", i);
                    SetRProp(data, "CurrentPeopleIndex", rotation);
                }
                ReplaceItems(source.People, original);
            }
            source.Detach?.Invoke();
            source.Save();
            throw;
        }
        try { source.Refresh?.Invoke(); }
        catch (Exception ex) when (ex is TargetInvocationException or InvalidOperationException)
        { Logger.Warn($"插件名单已保存，刷新显示失败：{ex.GetType().Name}"); }
        return true;
    });

    private static RosterSource OpenRoster(string plugin, string target) => plugin switch
    {
        "extraisland" => OpenExtraIsland(),
        "birthdayisland" => OpenBirthdayIsland(),
        "dutyisland" => OpenDutyIsland(target),
        _ => throw new InvalidOperationException("未找到名单适配。")
    };

    private static RosterSource OpenExtraIsland()
    {
        AuthorizeRoster(PluginIntegrationService.ExtraIslandId, "ExtraIsland");
        var handlers = RType("ExtraIsland", "ExtraIsland.Shared.GlobalConstants+Handlers");
        var handler = RStatic(handlers, "OnDuty");
        var data = RProp(handler, "Data") ?? throw Incompatible("ExtraIsland 值日数据");
        var path = RosterPath(PluginIntegrationService.ExtraIslandId, "Persisted", "OnDuty.json");
        return new("rotation", "ExtraIsland · 值日轮换名单", path, data, RList(data, "Peoples"),
            RType("ExtraIsland", "ExtraIsland.ConfigHandlers.OnDutyPersistedConfigData+PeopleItem"),
            RAction(handler, "Save"), root => JsonArrayAt(root, "Peoples"), data);
    }

    private static RosterSource OpenBirthdayIsland()
    {
        AuthorizeRoster(PluginIntegrationService.BirthdayIslandId, "生日显示插件");
        var serviceType = RType("BirthdayIsland", "BirthdayIsland.Services.BirthdayDataService");
        var service = IAppHost.Host?.Services.GetService(serviceType) ?? throw Incompatible("生日插件服务");
        return new("birthdays", "生日显示插件 · 生日名单", RosterPath(PluginIntegrationService.BirthdayIslandId, "birthdays.json"),
            service, RList(service, "People"), RType("BirthdayIsland", "BirthdayIsland.Models.BirthdayPerson"),
            RAction(service, "Save"), root => JsonArrayAt(root, "People"));
    }

    private static object[] RosterItems(RosterSource source) => (source.ExtraRotation == null ? source.People.Cast<object>()
        : source.People.Cast<object>().OrderBy(item => (int)RProp(item, "Index")!)).ToArray();

    private static PluginRosterEntry[] ReadRoster(RosterSource source, string plugin) => RosterItems(source)
        .Select(item => plugin == "birthdayisland"
            ? new PluginRosterEntry((string)RProp(item, "Name")!, DateOnly.FromDateTime((DateTime)RProp(item, "Birthday")!),
                RProp(item, "ClassName") as string, RProp(item, "Remark") as string, RProp(item, "RawBirthday") as string ?? "")
            : new PluginRosterEntry((string)RProp(item, "Name")!)).ToArray();

    private static PluginRosterEntry[] ReadPersisted(RosterSource source, string plugin, bool allowUnassigned = false)
    {
        var data = source.ReadPeople(new ClassIslandSettingsFile(source.Path).Read());
        if (data == null && allowUnassigned) return [];
        if (data == null) throw Incompatible("已保存的名单");
        var rows = data.Select(row => row as JsonObject ?? throw Incompatible("已保存的人员条目"));
        if (plugin == "extraisland") rows = rows.OrderBy(item => ClassIslandSettingsFile.Find(item, "Index")?.GetValue<int>());
        return rows.Select(item => plugin == "birthdayisland"
            ? new PluginRosterEntry(JString(item, "Name") ?? "", DateOnly.FromDateTime(ClassIslandSettingsFile.Find(item, "Birthday")?.GetValue<DateTime>()
                    ?? throw Incompatible("生日日期")),
                JString(item, "ClassName"), JString(item, "Remark"), JString(item, "RawBirthday") ?? "")
            : new PluginRosterEntry(JString(item, "Name") ?? "")).ToArray();
    }

    private static object NewRosterPerson(Type type, PluginRosterEntry entry)
    {
        var item = Activator.CreateInstance(type) ?? throw Incompatible("人员模型");
        SetRosterPerson(item, entry);
        return item;
    }

    private static void SetRosterPerson(object item, PluginRosterEntry entry)
    {
        SetRProp(item, "Name", entry.Name);
        if (entry.Birthday is not { } date) return;
        if (RProp(item, "Birthday") is not DateTime before || DateOnly.FromDateTime(before) != date)
            SetRProp(item, "Birthday", date.ToDateTime(TimeOnly.MinValue));
        SetRProp(item, "RawBirthday", entry.RawBirthday ?? "");
        SetRProp(item, "ClassName", entry.ClassName);
        SetRProp(item, "Remark", entry.Remark);
    }

    private static void ReplaceItems(IList target, IEnumerable<object> people)
    {
        target.Clear();
        foreach (var person in people) target.Add(person);
    }

    private static JsonObject? JsonObjectAt(JsonObject? item, string key) => item == null ? null : ClassIslandSettingsFile.Find(item, key) as JsonObject;
    private static JsonArray? JsonArrayAt(JsonObject? item, string key) => item == null ? null : ClassIslandSettingsFile.Find(item, key) as JsonArray;
    private static string? JString(JsonObject item, string key) => ClassIslandSettingsFile.Find(item, key)?.GetValue<string>();
    private static string RosterPath(string id, params string[] parts) => Path.Combine([CommonDirectories.AppConfigPath, "Plugins", id, .. parts]);

    private static string? FileDigest(string path)
    {
        try { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void AuthorizeRoster(string id, string label)
    {
        if (Plugin.SmartClassNotifierInstance?.Settings is not { } settings || !PluginIntegrationService.IsAuthorized(settings, id))
            throw new InvalidOperationException($"请先在 AIIsland 外部插件设置中授权 {label}。");
    }

    private static Type RType(string assembly, string name) => AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(item => item.GetName().Name == assembly)?.GetType(name) ?? throw Incompatible(name);
    private static object RStatic(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
        ?? type.GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) ?? throw Incompatible(type.Name);
    private static object? RProp(object item, string name) => (item.GetType().GetProperty(name) ?? throw Incompatible(name)).GetValue(item);
    private static void SetRProp(object item, string name, object? value)
        => (item.GetType().GetProperty(name) ?? throw Incompatible(name)).SetValue(item, value);
    private static IList RList(object item, string name) => RProp(item, name) as IList ?? throw Incompatible(name);
    private static Action RAction(object item, string name)
    {
        var method = item.GetType().GetMethod(name, Type.EmptyTypes) ?? throw Incompatible(name);
        return () => method.Invoke(item, null);
    }
    private static InvalidOperationException Incompatible(string item) => new($"插件尚未加载，或当前版本的 {item} 格式不兼容。");
}
