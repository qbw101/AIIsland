using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services;

/// <summary>值日表里的一个任务，例如「扫地」以及它安排的人。</summary>
public sealed record DutyStudentJob(string Name, IReadOnlyList<string> Workers);

internal sealed record DutyIslandJob(string Name, IReadOnlyList<string> Workers);

internal sealed record DutyIslandSnapshot(string PlanName, string Mode, IReadOnlyList<DutyIslandJob> Jobs)
{
    internal IReadOnlyList<string> Students => Jobs.SelectMany(job => job.Workers).Distinct().ToArray();
}

/// <summary>轮换设置快照；字段与 DutyIsland 的 RollSettings 一一对应。</summary>
internal readonly record struct DutyIslandRolling(int RollIndex, int RollDays, bool RollOnUnopenDay,
    bool SkipWeekend, DateOnly LastChangedDate, Guid[] Items);

/// <summary>
/// DutyIsland 只读适配：直接解析插件的 Config.json（DutyPlans / DutyPlanTemplates / Rolling），
/// 按上游 <c>DutyPlanService</c> 的同一套规则算出指定日期使用哪张值日表，再逐任务取执行者。
/// 这样比反射 CurrentDutyPlan 更准确：能查任意日期、能给出任务名，也不受跨插件加载上下文影响。
/// </summary>
internal static class DutyIslandReader
{
    /// <summary>上游 GlobalConstants.Guids.DutyPlanAttachedSettings。</summary>
    internal static readonly Guid AttachedSettingsId = Guid.Parse("4A0B491E-F6AF-431D-8D0C-B09AA8F5C661");

    /// <summary>DutyIsland 的 DutyPlanGetMode：0 课表附加设置，1 自动轮换。</summary>
    internal const int ModeAttachedSettings = 0;
    internal const int ModeAutoRolling = 1;

    internal static string ConfigPath => Path.Combine(Path.Combine(
        ClassIsland.Core.CommonDirectories.AppConfigPath, "Plugins"), "lrs2187.duty", "Config.json");

    internal static DutyIslandSnapshot? ReadFromFile(DateOnly date, Guid? jobFilter, Guid? attachedPlanGuid)
    {
        try
        {
            var path = ConfigPath;
            if (!File.Exists(path)) return null;
            // 插件随时可能写盘：允许读写共享，避免偶发占用导致整次读取失败。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return Parse(reader.ReadToEnd(), date, jobFilter, attachedPlanGuid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Info($"[DutyStudent] DutyIsland 配置读取失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 从 DutyIsland 运行时对象读取：Profile 在内存中的轮换索引可能尚未写盘，
    /// 所以优先用它，结构遵循 IDutyPlanService.Profile 与 DutyPlan / DutyPlanTemplate。
    /// 返回 null 表示运行时对象不可用，调用方再退回 Config.json。
    /// </summary>
    internal static DutyIslandSnapshot? ReadFromService(object? service, DateOnly date, Guid? jobFilter, Guid? attachedPlanGuid)
        => ReadFromService(service, date, jobFilter, attachedPlanGuid, useCurrent: false, out _);

    internal static DutyIslandSnapshot? ReadFromService(object? service, DateOnly date, Guid? jobFilter, Guid? attachedPlanGuid,
        bool useCurrent, out bool available)
    {
        available = false;
        try
        {
            if (service == null) return null;
            var profile = Read(service, "Profile");
            if (profile == null) return null;
            var mode = ReadMode(service);
            object? plan;
            if (useCurrent && service.GetType().GetProperty("CurrentDutyPlan") is { } currentProperty)
                plan = currentProperty.GetValue(service);
            else
            {
                var planGuid = mode == ModeAutoRolling ? ResolveRollingPlan(profile, date) : attachedPlanGuid;
                plan = planGuid is { } target && target != Guid.Empty ? Find(Read(profile, "DutyPlans"), target) : null;
            }
            available = true;
            if (plan == null) return null;
            var planName = Read(plan, "Name") as string ?? "值日表";
            var jobs = ReadLiveJobs(plan, Read(profile, "DutyPlanTemplates"),
                Read(plan, "TemplateGuid") as Guid?, jobFilter);
            return new DutyIslandSnapshot(planName, mode == ModeAutoRolling ? "自动轮换" : "课表附加设置", jobs);
        }
        catch (Exception ex)
        {
            available = false;
            Logger.Info($"[DutyStudent] DutyIsland 运行时对象读取失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>运行时对象的轮换设置，字段与 RollSettings 一致；内存中的索引优于磁盘。</summary>
    internal static Guid? ResolveRollingPlan(object profile, DateOnly target)
    {
        var rolling = Read(profile, "Rolling");
        if (rolling == null) return null;
        var items = new List<Guid>();
        if (Read(rolling, "RollItems") is System.Collections.IEnumerable rollItems)
        {
            foreach (var item in rollItems)
            {
                items.Add(Read(item, "DutyPlanGuid") is Guid guid ? guid : Guid.Empty);
            }
        }
        if (items.Count == 0) return null;
        if (Read(rolling, "LastChangedDate") is not DateOnly lastChanged || target < lastChanged) return null;
        var state = new DutyIslandRolling(
            Read(rolling, "RollIndex") as int? ?? 0,
            Read(rolling, "RollDays") as int? ?? 1,
            Read(rolling, "RollOnUnopenDay") as bool? ?? false,
            Read(rolling, "SkipWeekend") as bool? ?? true,
            lastChanged,
            items.ToArray());
        var plan = items[RollIndexFor(state, target)];
        return plan == Guid.Empty ? null : plan;
    }

    private static int ReadMode(object service)
    {
        var globals = service.GetType().Assembly.GetType("DutyIsland.Shared.GlobalConstants");
        var config = Read(globals, "Config", isStatic: true);
        var data = Read(config, "Data");
        return ModeCode(Read(data, "DutyPlanGetMode")) ?? ModeAttachedSettings;
    }

    internal static int? ModeCode(object? value) => value?.ToString() switch
    {
        "AutoRolling" or "1" => ModeAutoRolling,
        "AttachedSettings" or "0" => ModeAttachedSettings,
        _ => null
    };

    private static List<DutyIslandJob> ReadLiveJobs(object plan, object? templates, Guid? templateGuid, Guid? jobFilter)
    {
        var jobs = new List<DutyIslandJob>();
        var assignments = Read(plan, "WorkerDictionary");
        var template = templateGuid is { } id ? Find(templates, id) : null;
        var templateItems = Read(template, "WorkerTemplateDictionary");
        var source = templateItems ?? assignments;
        if (source is not System.Collections.IEnumerable pairs) return jobs;

        foreach (var pair in pairs)
        {
            if (Read(pair, "Key") is not Guid jobGuid) continue;
            if (jobFilter is { } filter && filter != Guid.Empty && filter != jobGuid) continue;
            var name = Read(Read(pair, "Value"), "Name") as string;
            if (string.IsNullOrWhiteSpace(name)) name = "值日任务";
            var workers = new List<string>();
            var item = Find(assignments, jobGuid);
            if (Read(item, "Workers") is System.Collections.IEnumerable people)
            {
                foreach (var person in people)
                {
                    if (Read(person, "Name") is string worker && worker.Length > 0 && !workers.Contains(worker))
                        workers.Add(worker);
                }
            }
            jobs.Add(new DutyIslandJob(name, workers));
        }
        return jobs;
    }

    private static object? Find(object? dictionary, Guid key)
    {
        if (dictionary is not System.Collections.IEnumerable pairs) return null;
        foreach (var pair in pairs)
        {
            if (Read(pair, "Key") is Guid current && current == key) return Read(pair, "Value");
        }
        return null;
    }

    private static object? Read(object? source, string name, bool isStatic = false)
    {
        if (source == null) return null;
        var type = isStatic ? (Type)source : source.GetType();
        var flags = BindingFlags.Public | BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        try { return type.GetProperty(name, flags)?.GetValue(isStatic ? null : source); }
        catch (TargetInvocationException) { return null; }
    }

    /// <summary>
    /// 解析 Config.json。attachedPlanGuid 由宿主按目标日期的课表附加设置解析后传入；
    /// 取用模式为「自动轮换」时忽略它。
    /// </summary>
    internal static DutyIslandSnapshot? Parse(string json, DateOnly date, Guid? jobFilter, Guid? attachedPlanGuid)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!TryGet(root, "Profile", out var profile)) return null;
        var mode = TryGet(root, "DutyPlanGetMode", out var modeValue)
            ? ModeCode(modeValue) : ModeAttachedSettings;
        if (mode == null) return null;

        var plans = TryGet(profile, "DutyPlans", out var plansValue) ? plansValue : default;
        var templates = TryGet(profile, "DutyPlanTemplates", out var templatesValue) ? templatesValue : default;

        var planGuid = mode == ModeAutoRolling
            ? ResolveRollingPlan(profile, date)
            : attachedPlanGuid;
        if (planGuid is not { } target || target == Guid.Empty) return null;
        if (!TryGetObject(plans, target.ToString(), out var plan)) return null;

        var planName = ReadString(plan, "Name") ?? "值日表";
        var jobs = ReadJobs(plan, templates, jobFilter);
        return new DutyIslandSnapshot(planName, mode == ModeAutoRolling ? "自动轮换" : "课表附加设置", jobs);
    }

    /// <summary>按上游 UpdateRollingIndex 的算法推算目标日期的轮换索引，不修改插件状态。</summary>
    internal static Guid? ResolveRollingPlan(JsonElement profile, DateOnly target)
    {
        if (!TryGet(profile, "Rolling", out var rolling)) return null;
        var items = new List<Guid>();
        if (TryGet(rolling, "RollItems", out var rollItems) && rollItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rollItems.EnumerateArray())
            {
                items.Add(Guid.TryParse(ReadString(item, "DutyPlanGuid"), out var guid) ? guid : Guid.Empty);
            }
        }
        if (items.Count == 0) return null;
        if (!DateOnly.TryParse(ReadString(rolling, "LastChangedDate"), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var lastChanged) || target < lastChanged) return null;

        // 默认值与上游 RollSettings 保持一致：间隔 1 天、跳过周末、未打开不轮换。
        var state = new DutyIslandRolling(
            ReadInt(rolling, "RollIndex") ?? 0,
            ReadInt(rolling, "RollDays") ?? 1,
            ReadBool(rolling, "RollOnUnopenDay", false),
            ReadBool(rolling, "SkipWeekend", true),
            lastChanged,
            items.ToArray());
        var plan = items[RollIndexFor(state, target)];
        return plan == Guid.Empty ? null : plan;
    }

    /// <summary>
    /// 与 <c>DutyPlanService.UpdateRollingIndex</c> 等价：只向前推进；未开启「未打开也轮换」时，
    /// 超过一个间隔才前进一次；跳过周末时，周末当天不推进。
    /// </summary>
    internal static int RollIndexFor(DutyIslandRolling state, DateOnly target)
    {
        var dayDelta = target.DayNumber - state.LastChangedDate.DayNumber;
        var changes = 0;
        if (dayDelta > 0)
        {
            if (state.RollOnUnopenDay)
            {
                var group = 0;
                var day = state.LastChangedDate.ToDateTime(TimeOnly.MinValue);
                for (var i = 0; i < dayDelta; i++)
                {
                    day = day.AddDays(1);
                    if (state.SkipWeekend && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                    group++;
                    if (group >= state.RollDays) { changes++; group = 0; }
                }
            }
            else if (dayDelta > state.RollDays
                     && (!state.SkipWeekend || target.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
            {
                changes = 1;
            }
        }

        var index = (long)Math.Max(0, state.RollIndex) + changes;
        return (int)(index % state.Items.Length);
    }

    private static List<DutyIslandJob> ReadJobs(JsonElement plan, JsonElement templates, Guid? jobFilter)
    {
        var jobs = new List<DutyIslandJob>();
        var workerDictionary = TryGet(plan, "WorkerDictionary", out var workers) ? workers : default;
        var templateGuid = ReadString(plan, "TemplateGuid");
        var templateItems = default(JsonElement);
        if (Guid.TryParse(templateGuid, out var templateId)
            && TryGetObject(templates, templateId.ToString(), out var template)
            && TryGet(template, "WorkerTemplateDictionary", out var items))
        {
            templateItems = items;
        }

        // 以模板顺序列出任务；没有模板时退回值日表自己的条目。
        if (templateItems.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in templateItems.EnumerateObject())
            {
                AddJob(jobs, property.Name, property.Value, workerDictionary, jobFilter);
            }
            return jobs;
        }
        if (workerDictionary.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in workerDictionary.EnumerateObject())
            {
                AddJob(jobs, property.Name, default, workerDictionary, jobFilter);
            }
        }
        return jobs;
    }

    private static void AddJob(List<DutyIslandJob> jobs, string templateItemId, JsonElement templateItem,
        JsonElement workerDictionary, Guid? jobFilter)
    {
        if (!Guid.TryParse(templateItemId, out var jobGuid)) return;
        if (jobFilter is { } filter && filter != Guid.Empty && filter != jobGuid) return;

        var name = ReadString(templateItem, "Name");
        if (string.IsNullOrWhiteSpace(name)) name = "值日任务";
        var workers = new List<string>();
        if (TryGetObject(workerDictionary, templateItemId, out var item)
            && TryGet(item, "Workers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var worker in list.EnumerateArray())
            {
                var workerName = ReadString(worker, "Name");
                if (!string.IsNullOrWhiteSpace(workerName) && !workers.Contains(workerName)) workers.Add(workerName);
            }
        }
        jobs.Add(new DutyIslandJob(name, workers));
    }

    /// <summary>读取课表附加设置里的值日表 Guid；未启用或没填时不生效。</summary>
    internal static Guid? ReadAttachedPlanGuid(object? attachedObject)
    {
        if (attachedObject == null) return null;
        JsonElement element;
        if (attachedObject is JsonElement json) element = json;
        else
        {
            using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(attachedObject));
            element = serialized.RootElement.Clone();
        }
        if (!ReadBool(element, "IsAttachSettingsEnabled")) return null;
        return Guid.TryParse(ReadString(element, "DutyPlanGuid"), out var guid) && guid != Guid.Empty ? guid : null;
    }

    private static bool TryGetObject(JsonElement parent, string key, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in parent.EnumerateObject())
        {
            if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return value.ValueKind == JsonValueKind.Object;
            }
        }
        return false;
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
        => TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static int? ReadInt(JsonElement element, string name)
        => TryGet(element, name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static bool ReadBool(JsonElement element, string name, bool fallback = false)
    {
        if (!TryGet(element, name, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }
}
