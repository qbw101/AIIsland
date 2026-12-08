using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Enums;
using ClassIsland.Core.Models.Ruleset;
using ClassIsland.Shared.Enums;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class ClassIslandBridge
{
    public IReadOnlyList<AutomationOption> AutomationConditions() => OnUi(() =>
        (IReadOnlyList<AutomationOption>)IRulesetService.Rules.Values
            .Select(info => new AutomationOption(info.Id, info.Name)).OrderBy(info => info.Name).ToArray());

    public JsonElement? AutomationConditionSettings(string id) => OnUi(() =>
    {
        var type = ResolveWorkflowCondition(id).SettingsType;
        return type == null ? (JsonElement?)null :
            JsonSerializer.SerializeToElement(CreateWorkflowSettings(type, new(id, null)), WorkflowSettingsJson);
    });

    private static RuleRegistryInfo ResolveWorkflowCondition(string id) =>
        IRulesetService.Rules.TryGetValue(id, out var info) ? info :
            throw new InvalidOperationException($"当前 ClassIsland 没有注册条件「{id}」。");

    private static bool IsSubjectCondition(string id) => id is
        "classisland.lessons.currentSubject" or "classisland.lessons.nextSubject" or "classisland.lessons.previousSubject";

    public IReadOnlyList<AutomationOption>? AutomationConditionOptions(string id) => OnUi<IReadOnlyList<AutomationOption>?>(() =>
    {
        if (IsSubjectCondition(id))
            return Plugin.ProfileService?.Profile?.Subjects
                .Where(pair => pair.Key != Guid.Empty)
                .Select(pair => new AutomationOption(pair.Key.ToString(), pair.Value.Name))
                .OrderBy(option => option.Name, StringComparer.CurrentCulture).ToArray() ?? [];
        if (id != "classisland.lessons.timeState") return null;
        return Enum.GetValues<TimeState>().Select(state => new AutomationOption(state.ToString(), state switch
        {
            TimeState.None => "无", TimeState.OnClass => "上课", TimeState.PrepareOnClass => "准备上课",
            TimeState.Breaking => "课间休息", TimeState.AfterSchool => "放学", _ => state.ToString()
        })).ToArray();
    });

    private static object? CreateConditionSettings(WorkflowConditionDraft item)
    {
        var type = ResolveWorkflowCondition(item.Id).SettingsType;
        var settings = CreateWorkflowSettings(type, new(item.Id, item.Settings));
        // The concrete settings types belong to the host executable, outside the public SDK.
        if (IsSubjectCondition(item.Id) && (type?.GetProperty("SubjectId")?.GetValue(settings) is not Guid subjectId
            || subjectId == Guid.Empty || Plugin.ProfileService?.Profile?.Subjects.ContainsKey(subjectId) != true))
            throw new InvalidOperationException($"条件「{item.Id}」需要当前档案中有效的 SubjectId。请用 automation_list 查询该 condition_id 的科目选项。");
        if (item.Id == "classisland.lessons.timeState" && (type?.GetProperty("State")?.GetValue(settings) is not TimeState state
            || !Enum.IsDefined(state)))
            throw new InvalidOperationException("时间状态条件的 State 无效。请用 automation_list 查询该 condition_id 的状态选项。");
        return settings;
    }

    private static RulesetLogicalMode ConditionMode(string mode) => mode switch
    {
        "all" => RulesetLogicalMode.And,
        "any" => RulesetLogicalMode.Or,
        _ => throw new InvalidOperationException("条件组合方式应为 all（全部满足）或 any（任一满足）。")
    };

    private static Ruleset BuildWorkflowConditions(WorkflowConditionsDraft draft)
    {
        var conditions = new Ruleset { Mode = ConditionMode(draft.Mode), Groups = [] };
        foreach (var group in draft.Groups)
        {
            var built = new RuleGroup { Mode = ConditionMode(group.Mode), IsEnabled = true, Rules = [] };
            foreach (var item in group.Rules)
            {
                built.Rules.Add(new Rule
                {
                    Id = item.Id, IsReversed = item.Reversed,
                    Settings = CreateConditionSettings(item)
                });
            }
            conditions.Groups.Add(built);
        }
        return conditions;
    }

    private static string DescribeWorkflowConditions(WorkflowConditionsDraft draft) =>
        DescribeWorkflowConditions(BuildWorkflowConditions(draft));

    private static string DescribeWorkflowConditions(Ruleset conditions)
    {
        static string Label(RulesetLogicalMode mode) => mode == RulesetLogicalMode.And ? "全部满足" : "任一满足";
        var lines = new List<string> { $"条件组：{Label(conditions.Mode)}{(conditions.IsReversed ? "，结果取反" : "")}" };
        for (var i = 0; i < conditions.Groups.Count; i++)
        {
            var group = conditions.Groups[i];
            lines.Add($"第 {i + 1} 组（{Label(group.Mode)}{(group.IsReversed ? "，结果取反" : "")}{(group.IsEnabled ? "" : "，已停用")}）");
            foreach (var rule in group.Rules)
            {
                var name = IRulesetService.Rules.TryGetValue(rule.Id, out var info) ? info.Name : "未注册条件";
                var value = PersistedSettings(rule.Settings);
                var settings = value == null ? "" : " " + JsonSerializer.Serialize(value, WorkflowSettingsJson);
                if (IsSubjectCondition(rule.Id) && value is JsonElement { ValueKind: JsonValueKind.Object } data
                    && data.TryGetProperty("SubjectId", out var id) && id.ValueKind == JsonValueKind.String
                    && id.TryGetGuid(out var subjectId)
                    && Plugin.ProfileService?.Profile?.Subjects.TryGetValue(subjectId, out var subject) == true)
                    settings = $" {subject.Name}";
                lines.Add($"  {(rule.IsReversed ? "取反 · " : "")}{name}（{rule.Id}）{settings}");
            }
        }
        return string.Join('\n', lines);
    }
}
