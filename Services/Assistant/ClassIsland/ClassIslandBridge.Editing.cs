using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.AISmartClass.Models.Automation;
using ClassIsland.AISmartClass.Services.Automation.Actions;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.Automation;
using ClassIsland.Shared;
using ClassIsland.Shared.Helpers;
using ClassIsland.Shared.Models.Automation;
using Microsoft.Extensions.DependencyInjection;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    public IReadOnlyList<HostSetting> HostSettings() => OnUi(ClassIslandHostSettings.List);

    public void SetHostSetting(HostSetting expected, object value) =>
        OnUi(() => { ClassIslandHostSettings.Set(expected, value); return true; });

    public IReadOnlyList<string> Subjects() => OnUi(() => Plugin.ProfileService?.Profile?.Subjects.Values
        .Select(subject => subject.Name).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray() ?? []);

    private static readonly IReadOnlyDictionary<string, (string Id, string Label)> WorkflowTriggers =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["after_school"] = ("classisland.lessons.onAfterSchool", "放学时"),
            ["class_start"] = ("classisland.lessons.onClass", "上课时"),
            ["break_start"] = ("classisland.lessons.onBreakingTime", "课间开始时")
        };

    private const string RefreshAction = "aiisland.refresh-components";
    private static readonly JsonSerializerOptions WorkflowSettingsJson = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly IReadOnlyDictionary<string, (AiIslandRefreshTarget Id, string Label)> WorkflowTargets =
        new Dictionary<string, (AiIslandRefreshTarget, string)>(StringComparer.Ordinal)
        {
            ["schedule"] = (AiIslandRefreshTarget.ScheduleSummary, "课表总结"),
            ["hint"] = (AiIslandRefreshTarget.LearningHint, "学习提示"),
            ["homework"] = (AiIslandRefreshTarget.HomeworkEstimate, "作业量估算")
        };

    internal static string DescribeWorkflow(WorkflowDraft draft)
    {
        var lines = new List<string> { $"名称：{draft.Name}" };
        if (draft.Trigger is { } trigger)
            lines.Add("触发：" + (WorkflowTriggers.TryGetValue(trigger, out var selected) ? selected.Label
                : throw new InvalidOperationException("请选择已支持的自动化触发器。")));
        if (draft.Target is { } target)
            lines.Add("动作：" + (target == "tomorrow_schedule" ? "工作日静默显示明日课表"
                : WorkflowTargets.TryGetValue(target, out var selected) ? "刷新 " + selected.Label
                : throw new InvalidOperationException("请选择已支持的自动化动作。")));
        if (draft.Enabled is { } enabled) lines.Add(enabled ? "状态：启用" : "状态：停用");
        return string.Join('\n', lines);
    }

    public IReadOnlyList<AutomationOption> AutomationActions() => OnUi(() =>
        (IReadOnlyList<AutomationOption>)IActionService.ActionInfos.Values
            .Select(info => new AutomationOption(info.Id, info.Name)).OrderBy(info => info.Name).ToArray());

    public IReadOnlyList<AutomationOption> AutomationTriggers() => OnUi(() =>
        (IReadOnlyList<AutomationOption>)IAutomationService.RegisteredTriggers
            .Select(info => new AutomationOption(info.Id, info.Name)).OrderBy(info => info.Name).ToArray());

    public JsonElement? AutomationSettings(string id, bool trigger) => OnUi(() =>
    {
        var (_, type) = ResolveWorkflowItem(id, trigger);
        return type == null ? (JsonElement?)null :
            JsonSerializer.SerializeToElement(CreateWorkflowSettings(type, new(id, null)), WorkflowSettingsJson);
    });

    public string PreviewWorkflow(WorkflowDraft draft) => OnUi(() =>
    {
        var lines = new List<string> { DescribeWorkflow(draft) };
        if (draft.Triggers != null)
            lines.AddRange(draft.Triggers.Select(item => DescribeWorkflowItem(item, true)));
        if (draft.Actions != null)
            lines.AddRange(draft.Actions.Select(item => DescribeWorkflowItem(item, false)));
        if (draft.AppendActions != null)
            lines.AddRange(draft.AppendActions.Select(item => "追加" + DescribeWorkflowItem(item, false)));
        if (draft.Conditions != null)
            lines.Add(DescribeWorkflowConditions(draft.Conditions));
        return string.Join('\n', lines);
    });

    private static string DescribeWorkflowItem(WorkflowItemDraft item, bool trigger)
    {
        var (name, type) = ResolveWorkflowItem(item.Id, trigger);
        var settings = CreateWorkflowSettings(type, item);
        return $"{(trigger ? "触发" : "动作")}：{name}（{item.Id}）"
            + (settings == null ? "" : "\n" + JsonSerializer.Serialize(settings, WorkflowSettingsJson));
    }

    private static (string Name, Type? SettingsType) ResolveWorkflowItem(string id, bool trigger)
    {
        if (trigger)
        {
            var info = IAutomationService.RegisteredTriggers.FirstOrDefault(item => item.Id == id)
                ?? throw new InvalidOperationException($"当前 ClassIsland 没有注册触发器「{id}」。");
            return (info.Name, FindSettingsType(info.TriggerType, typeof(TriggerBase<>)));
        }

        if (!IActionService.ActionInfos.TryGetValue(id, out var action))
            throw new InvalidOperationException($"当前 ClassIsland 没有注册动作「{id}」。");
#pragma warning disable CS0618 // Already installed plugins can still register V2 actions.
        if (IActionService.ObsoleteActionHandlers.TryGetValue(id, out var legacy))
            return (action.Name, legacy.Item1 == typeof(object) ? null : legacy.Item1);
#pragma warning restore CS0618
        var instance = IAppHost.Host?.Services.GetKeyedService<ActionBase>(id)
            ?? throw new InvalidOperationException($"已注册的动作「{action.Name}」当前不可用。");
        return (action.Name, FindSettingsType(instance.GetType(), typeof(ActionBase<>)));
    }

    private static Type? FindSettingsType(Type? type, Type genericBase)
    {
        for (; type != null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == genericBase)
                return type.GetGenericArguments()[0];
        return null;
    }

    private static object? CreateWorkflowSettings(Type? type, WorkflowItemDraft item)
    {
        if (type == null)
        {
            if (item.Settings is { } settings && settings.EnumerateObject().Any())
                throw new InvalidOperationException($"「{item.Id}」没有可配置的参数。");
            return null;
        }

        try
        {
            var value = item.Settings is { } supplied
                ? supplied.Deserialize(type, WorkflowSettingsJson)
                : Activator.CreateInstance(type);
            if (value == null) throw new InvalidOperationException($"「{item.Id}」需要有效的设置对象。");
            System.ComponentModel.DataAnnotations.Validator.ValidateObject(value,
                new System.ComponentModel.DataAnnotations.ValidationContext(value), validateAllProperties: true);
            return value;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or MissingMethodException
            or System.ComponentModel.DataAnnotations.ValidationException)
        {
            throw new InvalidOperationException($"「{item.Id}」的设置无法读取。{ex.Message}", ex);
        }
    }

    public WorkflowEditSnapshot ReadWorkflow(string? name) => OnUi(() =>
    {
        var workflows = (IAppHost.TryGetService<IAutomationService>()
            ?? throw new InvalidOperationException("ClassIsland 自动化服务尚未就绪。")).Workflows;
        if (name == null) return new WorkflowEditSnapshot(workflows, null, null, "新建规则");
        var matches = workflows.Where(item => SameName(item.ActionSet.Name, name)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(matches.Length == 0 ? "找不到指定规则。"
                : "存在同名规则，请先在 ClassIsland 中区分名称。");
        var workflow = matches[0];
        var triggers = string.Join('、', workflow.Triggers.Select(item => item.AssociatedTriggerInfo?.Name ?? item.Id));
        var actions = string.Join('、', workflow.ActionSet.ActionItems.Select(item =>
            IActionService.ActionInfos.TryGetValue(item.Id, out var info) ? info.Name : item.Id));
        var conditions = workflow.IsConditionEnabled ? DescribeWorkflowConditions(workflow.Ruleset) : "条件：未启用";
        return new WorkflowEditSnapshot(workflows, workflow, WorkflowSnapshot(workflow).GetRawText(),
            $"名称：{workflow.ActionSet.Name}\n状态：{(workflow.ActionSet.IsEnabled ? "启用" : "停用")}\n触发：{triggers}\n{conditions}\n动作：{actions}");
    });

    public void SaveWorkflow(WorkflowEditSnapshot expected, WorkflowDraft draft) => OnUi(() =>
    {
        ClassIslandHostSettings.EnsureEditable();
        var service = IAppHost.TryGetService<IAutomationService>()
            ?? throw new InvalidOperationException("ClassIsland 自动化服务尚未就绪。");
        var workflows = service.Workflows;
        if (!ReferenceEquals(expected.Collection, workflows))
            throw new InvalidOperationException("自动化配置已切换，请重新预览。");
        var existing = expected.Workflow as Workflow;
        if (existing != null && (!workflows.Contains(existing)
            || WorkflowSnapshot(existing).GetRawText() != expected.Version))
            throw new InvalidOperationException("规则在确认前已变化，请重新预览。");
        if (workflows.Any(item => !ReferenceEquals(item, existing) && SameName(item.ActionSet.Name, draft.Name)))
            throw new InvalidOperationException($"已有名为「{draft.Name}」的规则。如要编辑，请在 existing 中指定原规则名称。");
        if (existing?.ActionSet.IsWorking == true)
            throw new InvalidOperationException("规则正在运行，请稍后编辑。");

        var triggerId = draft.Trigger == null ? null : WorkflowTriggers[draft.Trigger].Id;
        if (triggerId != null && !IAutomationService.RegisteredTriggers.Any(item => item.Id == triggerId))
            throw new InvalidOperationException("当前 ClassIsland 版本没有注册所选触发器。");
        var workflow = existing ?? new Workflow();
        var originalName = workflow.ActionSet.Name;
        var originalEnabled = workflow.ActionSet.IsEnabled;
        var originalTriggers = workflow.Triggers.ToArray();
        var originalActions = workflow.ActionSet.ActionItems.ToArray();
        var originalConditions = workflow.Ruleset;
        var originalConditionEnabled = workflow.IsConditionEnabled;
        var conditions = draft.Conditions == null ? null : BuildWorkflowConditions(draft.Conditions);
        var triggers = draft.Triggers?.Select(item => new TriggerSettings
        {
            Id = item.Id, Settings = CreateWorkflowSettings(ResolveWorkflowItem(item.Id, true).SettingsType, item)
        }).ToArray();
        if (triggerId != null && (originalTriggers.Length != 1 || originalTriggers[0].Id != triggerId))
            triggers = [new TriggerSettings { Id = triggerId }];
        var actions = draft.Actions?.Select(item => new ActionItem
        {
            Id = item.Id, Settings = CreateWorkflowSettings(ResolveWorkflowItem(item.Id, false).SettingsType, item)
        }).ToArray();
        var appended = draft.AppendActions?.Select(item => new ActionItem
        {
            Id = item.Id, Settings = CreateWorkflowSettings(ResolveWorkflowItem(item.Id, false).SettingsType, item)
        }).ToArray();
        if (draft.Target is { } target)
        {
            var id = target == "tomorrow_schedule" ? ShowTomorrowScheduleAction.ActionId : RefreshAction;
            if (!IActionService.ActionInfos.ContainsKey(id))
                throw new InvalidOperationException($"当前 ClassIsland 没有注册动作「{id}」。");
            actions = [new ActionItem { Id = id, Settings = target == "tomorrow_schedule"
                ? null : new RefreshAiIslandComponentsSettings { Target = WorkflowTargets[target].Id } }];
        }

        try
        {
            workflow.ActionSet.Name = draft.Name;
            if (draft.Enabled is { } enabled) workflow.ActionSet.IsEnabled = enabled;
            if (triggers != null) ReplaceItems(workflow.Triggers, triggers);
            if (actions != null) ReplaceItems(workflow.ActionSet.ActionItems, actions);
            if (appended != null)
                foreach (var action in appended) workflow.ActionSet.ActionItems.Add(action);
            if (conditions != null)
            {
                workflow.Ruleset = conditions;
                workflow.IsConditionEnabled = true;
            }
            if (existing == null) workflows.Add(workflow);
            service.SaveConfig("AIIsland 助手保存自动化规则");
            if (!workflows.Contains(workflow) || !SameName(workflow.ActionSet.Name, draft.Name))
                throw new InvalidOperationException("自动化规则保存后核验失败。");
            VerifyWorkflowSaved(service, workflow);
            return true;
        }
        catch
        {
            if (existing == null) workflows.Remove(workflow);
            else
            {
                workflow.ActionSet.Name = originalName;
                workflow.ActionSet.IsEnabled = originalEnabled;
                if (triggers != null) ReplaceItems(workflow.Triggers, originalTriggers);
                if (actions != null) ReplaceItems(workflow.ActionSet.ActionItems, originalActions);
                if (appended != null)
                    foreach (var action in appended) workflow.ActionSet.ActionItems.Remove(action);
                if (conditions != null)
                {
                    workflow.Ruleset = originalConditions;
                    workflow.IsConditionEnabled = originalConditionEnabled;
                }
            }
            service.SaveConfig("AIIsland 助手还原未通过核验的自动化规则");
            throw;
        }
    });

    private static void ReplaceItems<T>(ICollection<T> items, IEnumerable<T> replacement)
    {
        // The host detaches trigger instances on individual Remove notifications.
        foreach (var current in items.ToArray()) items.Remove(current);
        foreach (var item in replacement) items.Add(item);
    }

    private static bool SameName(string? before, string after) =>
        string.Equals(before?.Trim(), after, StringComparison.OrdinalIgnoreCase);

    private static void VerifyWorkflowSaved(IAutomationService service, Workflow workflow)
    {
        // The public SDK owns saving. Hosts exposing their current file also support disk readback.
        var path = service.GetType().GetProperty("CurrentConfigPath")?.GetValue(service) as string;
        if (path == null) return;
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        VerifyWorkflowSaved(file.RootElement, workflow);
    }

    internal static void VerifyWorkflowSaved(JsonElement file, Workflow workflow)
    {
        var id = workflow.ActionSet.Guid;
        if (file.ValueKind != JsonValueKind.Array)
            throw new IOException("当前自动化配置不是规则数组。");
        foreach (var item in file.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("ActionSet", out var actionSet)
                || actionSet.ValueKind != JsonValueKind.Object || !actionSet.TryGetProperty("Guid", out var guid)
                || guid.ValueKind != JsonValueKind.String || !guid.TryGetGuid(out var savedId) || savedId != id)
                continue;
            var difference = FirstWorkflowDifference(item, WorkflowSnapshot(workflow), "$");
            if (difference != null)
                throw new IOException($"已找到规则「{workflow.ActionSet.Name}」，但保存后的 {difference} 与预览不一致。");
            return;
        }
        throw new IOException($"保存后在当前配置中找不到规则「{workflow.ActionSet.Name}」（{id}）。");
    }

    // The plugin and host can resolve different versions of System.Text.Json.
    // Project the configuration explicitly so runtime trigger metadata never reaches the serializer.
    internal static JsonElement WorkflowSnapshot(Workflow workflow) => JsonSerializer.SerializeToElement(new
    {
        workflow.IsConditionEnabled,
        Ruleset = new
        {
            workflow.Ruleset.Mode, workflow.Ruleset.IsReversed,
            Groups = workflow.Ruleset.Groups.Select(group => new
            {
                group.Mode, group.IsReversed, group.IsEnabled,
                Rules = group.Rules.Select(rule => new { rule.Id, rule.IsReversed, Settings = PersistedSettings(rule.Settings) })
            })
        },
        Triggers = workflow.Triggers.Select(item => new { item.Id, Settings = PersistedSettings(item.Settings) }).ToArray(),
        ActionSet = new
        {
            workflow.ActionSet.Name, workflow.ActionSet.IsEnabled, workflow.ActionSet.IsRevertEnabled,
            Actions = workflow.ActionSet.ActionItems.Select(item => new { item.Id, Settings = PersistedSettings(item.Settings) }).ToArray()
        }
    });

    private static object? PersistedSettings(object? settings)
    {
        if (settings == null || settings is JsonElement)
            return settings;
        // SaveConfig uses the host's System.Text.Json and options. The SDK's object round trip
        // produces its on-disk representation, including the host's names, ignores and converters.
        // In particular the host may persist the plugin refresh action as "Target" instead of "target".
        var element = settings.GetType().FullName == typeof(JsonElement).FullName
            ? settings : ConfigureFileHelper.CopyObject<object>(settings);
        if (element is JsonElement local) return local;
        var json = element.GetType().GetMethod(nameof(JsonElement.GetRawText), Type.EmptyTypes)?.Invoke(element, null) as string
            ?? throw new InvalidOperationException("无法读取宿主的自动化参数。");
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string? FirstWorkflowDifference(JsonElement saved, JsonElement expected, string path)
    {
        if (saved.ValueKind != expected.ValueKind) return path;
        if (expected.ValueKind == JsonValueKind.Object)
        {
            // Workflow nodes contain additional host state such as IsActive. Compare only the
            // persistent fields in the snapshot, but require each Settings payload to match exactly.
            foreach (var property in expected.EnumerateObject())
            {
                var field = $"{path}.{property.Name}";
                if (!saved.TryGetProperty(property.Name, out var actual)
                    && !(property.Name == "Actions" && saved.TryGetProperty("ActionItems", out actual)))
                {
                    if (property.Name == "Settings" && property.Value.ValueKind == JsonValueKind.Null) continue;
                    return field;
                }
                var difference = property.Name == "Settings"
                    ? (JsonElement.DeepEquals(actual, property.Value) ? null : field)
                    : FirstWorkflowDifference(actual, property.Value, field);
                if (difference != null) return difference;
            }
            return null;
        }
        if (expected.ValueKind == JsonValueKind.Array)
        {
            if (saved.GetArrayLength() != expected.GetArrayLength()) return path;
            var index = 0;
            foreach (var (actual, required) in saved.EnumerateArray().Zip(expected.EnumerateArray()))
            {
                var difference = FirstWorkflowDifference(actual, required, $"{path}[{index++}]");
                if (difference != null) return difference;
            }
            return null;
        }
        return JsonElement.DeepEquals(saved, expected) ? null : path;
    }
}
