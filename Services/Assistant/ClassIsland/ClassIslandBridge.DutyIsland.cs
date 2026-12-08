using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    private sealed record DutyIslandSource(object Config, object Settings, object Profile, object Service, string ConfigPath)
    {
        internal object? CurrentPlan => RProp(Service, "CurrentDutyPlan");
    }

    private sealed record DutyIslandTarget(PluginRosterTarget Summary, object Plan, object Assignments, object? Assignment);

    DutyIslandRosterCatalog IAssistantPluginRoster.DutyIslandCatalog() => OnUi(() =>
    {
        var source = ResolveDutyIsland();
        return ReadDutyIslandCatalog(source.Settings, source.Profile, source.CurrentPlan);
    });

    DutyIslandOption IAssistantPluginRoster.ReadDutyIslandOption(string key) => OnUi(() =>
    {
        var source = ResolveDutyIsland();
        var (owner, field, label) = DutyIslandOptionField(source, key);
        var value = DutyIslandOptionValue(key, RProp(owner, field) ?? throw Incompatible(label));
        return new DutyIslandOption(key, label, value, source.ConfigPath, owner, FileDigest(source.ConfigPath));
    });

    void IAssistantPluginRoster.SaveDutyIslandOption(DutyIslandOption before, object after, CancellationToken ct) => OnUi(() =>
    {
        ct.ThrowIfCancellationRequested();
        ClassIslandHostSettings.EnsureEditable();
        var source = ResolveDutyIsland();
        var (owner, field, label) = DutyIslandOptionField(source, before.Key);
        var initial = RProp(owner, field) ?? throw Incompatible(label);
        var file = new ClassIslandSettingsFile(source.ConfigPath);
        if (!ReferenceEquals(owner, before.Owner) || source.ConfigPath != before.Path || FileDigest(source.ConfigPath) != before.FileDigest ||
            !Equals(DutyIslandOptionValue(before.Key, initial), before.Value) ||
            !Equals(DutyIslandPersistedOption(file.Read(), field, before.Key), before.Value))
            throw new InvalidOperationException("DutyIsland 的设置在确认前已变化，或磁盘与运行时状态不同，请重新读取。");
        var replacement = before.Key == "mode" ? Enum.Parse(initial.GetType(), (string)after == "attached_settings" ? "AttachedSettings" : "AutoRolling") : after;
        var save = RAction(source.Config, "Save");
        try
        {
            SetRProp(owner, field, replacement);
            save();
            if (!Equals(RProp(owner, field), replacement) || !Equals(DutyIslandPersistedOption(file.Read(), field, before.Key), after))
                throw new IOException("DutyIsland 设置保存后回读不一致。");
        }
        catch
        {
            SetRProp(owner, field, initial);
            save();
            throw;
        }
        try { RAction(source.Service, "RefreshDutyPlan")(); }
        catch (Exception ex) when (ex is TargetInvocationException or InvalidOperationException)
        { Logger.Warn($"DutyIsland 设置已保存，当前值日表刷新失败：{ex.GetType().Name}"); }
        return true;
    });

    private static (object Owner, string Field, string Label) DutyIslandOptionField(DutyIslandSource source, string key)
    {
        if (key == "mode") return (source.Settings, "DutyPlanGetMode", "值日表来源");
        var rolling = RProp(source.Profile, "Rolling") ?? throw Incompatible("DutyIsland 轮换设置");
        return key switch
        {
            "roll_days" => (rolling, "RollDays", "轮换间隔"),
            "skip_weekend" => (rolling, "SkipWeekend", "跳过周末"),
            "roll_on_unopen_day" => (rolling, "RollOnUnopenDay", "未打开 ClassIsland 的日期也轮换"),
            _ => throw new InvalidOperationException("请选择值日表来源、轮换间隔、跳过周末或未打开时轮换。")
        };
    }

    private static object DutyIslandOptionValue(string key, object value) => key == "mode" ? DutyIslandMode(value.ToString()) : value;

    private static string DutyIslandMode(string? value) => DutyIslandReader.ModeCode(value) switch
    {
        DutyIslandReader.ModeAttachedSettings => "attached_settings",
        DutyIslandReader.ModeAutoRolling => "auto_rolling",
        _ => throw Incompatible("DutyIsland 值日表获取来源")
    };

    private static object? DutyIslandPersistedOption(JsonObject root, string field, string key)
    {
        if (key == "mode" && ClassIslandSettingsFile.Find(root, field) is JsonValue mode)
            return DutyIslandMode(mode.TryGetValue<string>(out var name) ? name
                : mode.TryGetValue<int>(out var number) ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
        var rolling = JsonObjectAt(JsonObjectAt(root, "Profile"), "Rolling");
        if (rolling == null || ClassIslandSettingsFile.Find(rolling, field) is not JsonValue value) return null;
        if (key == "roll_days" && value.TryGetValue<int>(out var days)) return days;
        return value.TryGetValue<bool>(out var enabled) ? enabled : null;
    }

    private static DutyIslandSource ResolveDutyIsland()
    {
        AuthorizeRoster(PluginIntegrationService.DutyIslandId, "DutyIsland");
        var config = RStatic(RType("DutyIsland", "DutyIsland.Shared.GlobalConstants"), "Config");
        var data = RProp(config, "Data") ?? throw Incompatible("DutyIsland 设置");
        var profile = RProp(data, "Profile") ?? throw Incompatible("DutyIsland 档案");
        // Resolve the contract from this profile's assembly instance, as ClassIsland isolates plugins.
        var service = DutyStudentService.ResolveDutyIslandService(profile.GetType().Assembly);
        if (service == null || !ReferenceEquals(RProp(service, "Profile"), profile))
            throw new InvalidOperationException("DutyIsland 的值日服务与配置档案未同步，请在插件中重新加载后查询。");
        if (config.GetType().GetField("ConfigPath")?.GetValue(config) is not string path || !Path.IsPathFullyQualified(path))
            throw Incompatible("DutyIsland 配置路径");
        return new(config, data, profile, service, path);
    }

    internal static DutyIslandRosterCatalog ReadDutyIslandCatalog(object settings, object profile, object? current)
    {
        var plans = GuidEntries(RProp(profile, "DutyPlans"));
        var active = plans.SingleOrDefault(pair => ReferenceEquals(pair.Value, current));
        var mode = DutyIslandMode(RProp(settings, "DutyPlanGetMode")?.ToString());
        DutyIslandRollingSummary? rolling = null;
        if (mode == "auto_rolling")
        {
            var configuration = RProp(profile, "Rolling") ?? throw Incompatible("DutyIsland 轮换设置");
            var slots = RList(configuration, "RollItems").Cast<object>().Select((item, index) =>
            {
                var planId = (Guid)RProp(item, "DutyPlanGuid")!;
                var name = plans.TryGetValue(planId, out var plan) ? RProp(plan, "Name") as string : null;
                return new DutyIslandRollSlot(index + 1, planId, name, (bool)RProp(item, "HasDutyPlan")!);
            }).ToArray();
            var position = (int)RProp(configuration, "RollIndex")!;
            rolling = new(position >= 0 && position < slots.Length ? position + 1 : null,
                (DateOnly)RProp(configuration, "LastChangedDate")!, (int)RProp(configuration, "RollDays")!,
                (bool)RProp(configuration, "SkipWeekend")!, (bool)RProp(configuration, "RollOnUnopenDay")!, slots);
        }
        var projects = DutyIslandTargets(profile, plans, current).Select(target => target.Summary)
            .OrderByDescending(target => target.Project!.IsCurrent).ToArray();
        return new(mode, active.Value == null ? null : active.Key, active.Value == null ? null : RProp(active.Value, "Name") as string,
            rolling, projects);
    }

    private static RosterSource OpenDutyIsland(string target)
    {
        var ids = target.Split('/');
        if (ids.Length != 2 || !Guid.TryParse(ids[0], out var planId) || !Guid.TryParse(ids[1], out var jobId))
            throw new InvalidOperationException("请提供查询返回的 DutyIsland 项目 ID。");
        var source = ResolveDutyIsland();
        var plans = GuidEntries(RProp(source.Profile, "DutyPlans"));
        var project = DutyIslandTargets(source.Profile, plans, source.CurrentPlan)
            .SingleOrDefault(item => item.Summary.Project is { } key && key.PlanId == planId && key.JobId == jobId)
            ?? throw new InvalidOperationException("该岗位已不属于值日表的当前模板，请重新查询。");
        var assignments = project.Assignments;
        var dictionary = assignments.GetType().GetInterfaces().SingleOrDefault(candidate => candidate.IsGenericType
            && candidate.GetGenericTypeDefinition() == typeof(IDictionary<,>) && candidate.GetGenericArguments()[0] == typeof(Guid))
            ?? throw Incompatible("DutyIsland 项目字典");
        var item = project.Assignment ?? Activator.CreateInstance(dictionary.GetGenericArguments()[1]) ?? throw Incompatible("DutyIsland 项目");
        Action? attach = project.Assignment == null ? () => dictionary.GetProperty("Item")!.SetValue(assignments, item, [jobId]) : null;
        Action? detach = project.Assignment == null ? () => dictionary.GetMethod("Remove", [typeof(Guid)])!.Invoke(assignments, [jobId]) : null;
        var workerType = item.GetType().Assembly.GetType("DutyIsland.Interface.Models.Duty.DutyWorkerItem")
            ?? throw Incompatible("DutyIsland 岗位人员");
        return new(project.Summary.Id, project.Summary.Label, source.ConfigPath, project.Plan, RList(item, "Workers"),
            workerType, RAction(source.Config, "Save"), root =>
            {
                var plansOnDisk = JsonObjectAt(JsonObjectAt(root, "Profile"), "DutyPlans");
                var plan = JsonObjectAt(plansOnDisk, planId.ToString("D"));
                if (plan == null || !Guid.TryParse(JString(plan, "TemplateGuid"), out var savedTemplate)
                    || savedTemplate != project.Summary.Project!.TemplateId)
                    throw Incompatible("磁盘上的 DutyIsland 值日表模板");
                return JsonArrayAt(JsonObjectAt(JsonObjectAt(plan, "WorkerDictionary"), jobId.ToString("D")), "Workers");
            }, Attach: attach, Detach: detach, Refresh: RAction(source.Service, "RefreshDutyPlan"), Project: project.Summary.Project);
    }

    private static IEnumerable<DutyIslandTarget> DutyIslandTargets(object profile, Dictionary<Guid, object> plans, object? current)
    {
        var templates = GuidEntries(RProp(profile, "DutyPlanTemplates"));
        foreach (var (planId, plan) in plans)
        {
            if (RProp(plan, "TemplateGuid") is not Guid templateId || !templates.TryGetValue(templateId, out var template)) continue;
            var assignments = RProp(plan, "WorkerDictionary") ?? throw Incompatible("DutyIsland 项目名单");
            var items = GuidEntries(assignments);
            foreach (var (jobId, job) in GuidEntries(RProp(template, "WorkerTemplateDictionary")))
            {
                items.TryGetValue(jobId, out var assignment);
                var details = new DutyIslandProject(planId, templateId, jobId, (string)RProp(template, "TemplateName")!,
                    (int)RProp(job, "WorkerCount")!, ReferenceEquals(plan, current), assignment != null);
                var summary = new PluginRosterTarget($"{planId:D}/{jobId:D}",
                    $"DutyIsland · {RProp(plan, "Name")} · {RProp(job, "Name")}", details);
                yield return new(summary, plan, assignments, assignment);
            }
        }
    }

    private static Dictionary<Guid, object> GuidEntries(object? source)
    {
        if (source is not IEnumerable items) throw Incompatible("DutyIsland 名单字典");
        var result = new Dictionary<Guid, object>();
        foreach (var item in items.Cast<object>())
            if (RProp(item, "Key") is Guid id && RProp(item, "Value") is { } value) result.Add(id, value);
        return result;
    }
}
