using System.Globalization;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed partial class AssistantClassIslandTools
{
    internal const string SettingsTool = "classisland_settings";
    internal const string WorkflowTool = "automation_save";
    internal const string ScheduleImportTool = "schedule_import_draft";
    internal const string ScheduleRecurringTool = "schedule_save_recurring";
    internal const string DutyWriteTool = "duty_set";

    internal static bool IsEditingTool(string tool) =>
        tool is SettingsTool or WorkflowTool or ScheduleImportTool or ScheduleRecurringTool or DutyWriteTool;

    private static readonly AssistantToolDefinition[] EditingDefinitions =
    [
        new(SettingsTool, "查询或修改 ClassIsland 设置。省略参数列出可用设置。布尔开关用 enabled，主题用 value（0 跟随系统，1 明亮，2 黑暗），背景不透明度用 value（0 到 1）。修改时需要确认。",
            Schema("""{"key":{"type":"string"},"enabled":{"type":"boolean"},"value":{"type":"number"}}""", [])),
        new(WorkflowTool, "新建或编辑 ClassIsland 自动化规则。先用 automation_list 取得已注册的 ID 和设置结构。"
            + "新建时提供 name、triggers 和 actions，编辑时用 existing 指定原名称。actions 整体替换，append_actions 仅追加。"
            + "conditions 指定执行条件，会整体替换并启用条件集。编辑时省略 conditions 保留原条件。保存前展示确认卡片。",
            Schema("""
            {"existing":{"type":"string","description":"待编辑的规则名；省略表示新建"},"name":{"type":"string"},
             "trigger":{"type":"string","description":"兼容旧版触发器短名"},
             "target":{"type":"string","enum":["schedule","hint","homework","tomorrow_schedule"]},"enabled":{"type":"boolean"},
             "triggers":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"settings":{"type":"object","additionalProperties":true}},"required":["id"],"additionalProperties":false}},
             "actions":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"settings":{"type":"object","additionalProperties":true}},"required":["id"],"additionalProperties":false}},
             "append_actions":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"settings":{"type":"object","additionalProperties":true}},"required":["id"],"additionalProperties":false}},
             "conditions":{"type":"object","description":"mode=all 表示所有条件组成立，any 表示任一条件组成立；每组内同理。reversed 表示该项取反。",
               "properties":{"mode":{"type":"string","enum":["all","any"]},"groups":{"type":"array","minItems":1,"items":{"type":"object","properties":{
                 "mode":{"type":"string","enum":["all","any"]},"rules":{"type":"array","minItems":1,"items":{"type":"object","properties":{
                   "id":{"type":"string"},"settings":{"type":"object","additionalProperties":true},"reversed":{"type":"boolean"}},
                   "required":["id"],"additionalProperties":false}}},"required":["mode","rules"],"additionalProperties":false}}},
               "required":["mode","groups"],"additionalProperties":false}}
            """, [])),
        new(ScheduleImportTool, "把用户提供的文字或视觉课表转为可检查的草稿。一个调用处理一日或周期内一列，返回节次、科目、时间和校验提示。"
            + "用户明确要求录入某一天时提供 apply_date。该日有对应节次且整节时刻留空时沿用宿主时段。新增科目需用户明确提出并传 create_missing_subjects，写入前确认。",
            Schema("""
            {"label":{"type":"string","description":"例如 周一 或 2026-11-23"},
             "cycle":{"type":"string","enum":["every","odd","even","unknown"]},
             "apply_date":{"type":"string","description":"仅应用到这一个日期，格式 YYYY-MM-DD，省略只出草稿"},
             "create_missing_subjects":{"type":"boolean","description":"确认时同时创建档案中尚不存在的科目"},
             "lessons":{"type":"array","items":{"type":"object","properties":{"period":{"type":"integer","minimum":1},
                "subject":{"type":"string"},"start":{"type":"string","description":"HH:mm 或空"},"end":{"type":"string","description":"HH:mm 或空"}},
                "required":["period","subject","start","end"],"additionalProperties":false}}}
            """, ["label", "cycle", "lessons"])),
        new(ScheduleRecurringTool, "在当前 ClassIsland 档案的当前分组批量创建长期课表。按星期、每周或单双周生效。"
            + "给每张日课表取一个名称并填写完整节次。遇到同分组冲突，只有用户明确要求替换时才传 replace_existing。保存前统一确认。",
            Schema("""
            {"days":{"type":"array","minItems":1,"maxItems":14,"items":{"type":"object","properties":{
               "name":{"type":"string","description":"命名日课表，例如 高一 · 周一"},
               "weekday":{"type":"integer","minimum":1,"maximum":7,"description":"星期一为 1，星期日为 7"},
               "cycle":{"type":"string","enum":["every","odd","even"]},
               "lessons":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object","properties":{
                 "period":{"type":"integer","minimum":1},"subject":{"type":"string"},
                 "start":{"type":"string","description":"HH:mm"},"end":{"type":"string","description":"HH:mm"}},
                 "required":["period","subject","start","end"],"additionalProperties":false}}},
               "required":["name","weekday","cycle","lessons"],"additionalProperties":false}},
             "replace_existing":{"type":"boolean","description":"停用被完整替换的冲突课表，保留档案中的原课表"},
             "create_missing_subjects":{"type":"boolean","description":"确认时同时添加尚未存在的科目"}}
            """, ["days"])),
        new(DutyWriteTool, "修改已授权 DutyList 的现有轮换批次、轮换日、时段和项目中的人员。无参数时列出可选位置，时段从 1 起算。"
            + "传入位置但省略 people 可查看该项目名单，提供 0 到 3 人表示替换。写入前显示轮换影响并确认。",
            Schema("""
            {"group":{"type":"string"},"day":{"type":"integer","minimum":1},"slot":{"type":"integer","minimum":1},
             "project":{"type":"string"},"people":{"type":"array","items":{"type":"string"},"maxItems":3}}
            """, []))
    ];

    private async Task<string> EditSettingAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(call.Arguments);
        var args = json.RootElement;
        var key = OptionalString(args, "key");
        var settings = bridge.HostSettings();
        if (key.Length == 0)
            return Serialize(new { status = "ok", settings, message = $"当前有 {settings.Count} 项可修改设置。" });
        var existing = settings.SingleOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Label, key, StringComparison.OrdinalIgnoreCase));
        if (existing == null) return Error("当前宿主没有开放该项设置，或该项受自动化叠层控制。");
        var enabled = OptionalBoolean(args, "enabled");
        var hasValue = args.TryGetProperty("value", out var input);
        if (enabled != null && hasValue) return Error("请只提供 enabled 或 value。");
        if (enabled != null && existing.Enabled == null) return Error("此设置使用 value 参数。");
        var value = hasValue ? ClassIslandHostSettings.ParseValue(existing.Key, input) : enabled as object;
        var before = ClassIslandHostSettings.DisplayValue(existing.Key, existing.Value);
        if (value == null || Equals(value, existing.Value))
            return Serialize(new { status = "unchanged", setting = existing, message = $"{existing.Label}当前为{before}。" });
        var after = ClassIslandHostSettings.DisplayValue(existing.Key, value);
        var mechanism = existing.IsLocalFile ? "保存到 ClassIsland 本地配置，重启后可核对。" : "通过 ClassIsland 设置服务保存。";
        var path = ClassIslandHostSettings.ConfigPaths().GetValueOrDefault("ClassIsland 全局设置");
        var detail = $"{existing.Label}\n{before} → {after}\n地址：{path}\n{mechanism}";
        if (approve == null) return Error("当前没有可用的确认界面。");
        if (!await approve(new AssistantApproval("settings", "修改 ClassIsland 设置", detail), ct).ConfigureAwait(false))
            return Rejected("已取消设置修改。");
        ct.ThrowIfCancellationRequested();
        bridge.SetHostSetting(existing, value);
        return Serialize(new { status = "ok", enabled, value, local_file = existing.IsLocalFile,
            change = new AssistantClassIslandChange(existing.Label,
                existing.IsLocalFile ? "已写入本地设置文件。" : "ClassIsland 设置已保存。", before, after, path),
            message = existing.IsLocalFile ? $"{existing.Label}已写入本地配置，可在重启 ClassIsland 后核对。"
                : $"{existing.Label}已设为{after}，保存核验通过。" });
    }

    private async Task<string> EditWorkflowAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(call.Arguments);
        var args = json.RootElement;
        CheckWorkflowFields(args, "automation_save", "existing", "name", "trigger", "target", "enabled",
            "triggers", "actions", "append_actions", "conditions");
        var existing = NullIfEmpty(OptionalString(args, "existing"));
        var name = NullIfEmpty(OptionalString(args, "name")) ?? existing;
        if (name == null || name.Length > 100) return Error("规则名称需为 1 到 100 字。");
        var trigger = NullIfEmpty(OptionalString(args, "trigger"));
        var target = NullIfEmpty(OptionalString(args, "target"));
        var enabled = OptionalBoolean(args, "enabled");
        var triggers = ReadWorkflowItems(args, "triggers");
        var actions = ReadWorkflowItems(args, "actions");
        var appended = ReadWorkflowItems(args, "append_actions");
        var conditions = ReadWorkflowConditions(args);
        if ((triggers != null && trigger != null) || (actions != null && target != null)
            || (appended != null && (actions != null || target != null || existing == null)))
            return Error("同一类型请只提交一种参数格式。");
        if (existing == null && (trigger == null && triggers == null || target == null && actions == null))
            return Error("新建规则需要提供触发器和动作。");
        if (existing != null && name == existing && trigger == null && target == null && enabled == null
            && triggers == null && actions == null && appended == null && conditions == null)
            return Error("请提供要修改的名称、触发器、动作、条件或启用状态。");
        if (existing == null && bridge.Automations().Any(rule =>
            string.Equals(rule.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            return Error($"已有规则「{name}」。若用户要修改该规则，请用 existing 指定原名称；若要新建独立规则，请使用其他名称。");
        var draft = new WorkflowDraft(name, trigger, target, existing == null ? enabled ?? true : enabled)
        {
            Triggers = triggers, Actions = actions, AppendActions = appended, Conditions = conditions
        };
        var preview = bridge.PreviewWorkflow(draft);
        var snapshot = bridge.ReadWorkflow(existing);
        var path = ClassIslandHostSettings.ConfigPaths().GetValueOrDefault("ClassIsland 当前自动化");
        var title = existing == null ? "新建自动化规则" : "编辑自动化规则";
        if (approve == null) return Error("当前没有可用的确认界面。");
        var card = new AssistantApproval("automation", title, preview)
        {
            BeforeText = existing == null ? null : snapshot.Description, AfterText = preview
        };
        if (!await approve(card, ct).ConfigureAwait(false)) return Rejected("已取消自动化规则保存。");
        ct.ThrowIfCancellationRequested();
        bridge.SaveWorkflow(snapshot, draft);
        return Serialize(new { status = "ok", name, message = $"规则「{name}」已通过 ClassIsland 保存。",
            change = new AssistantClassIslandChange(title, $"规则「{name}」已保存。",
                existing == null ? null : snapshot.Description, preview, path) });
    }

    private static WorkflowItemDraft[]? ReadWorkflowItems(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var items)) return null;
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 32)
            throw new InvalidOperationException($"{key} 需要包含 1 到 32 个项目。");
        return items.EnumerateArray().Select(item =>
        {
            CheckWorkflowFields(item, key, "id", "settings");
            return ReadWorkflowItem(item, key);
        }).ToArray();
    }

    private static WorkflowItemDraft ReadWorkflowItem(JsonElement item, string label)
    {
        var id = OptionalString(item, "id");
        if (id.Length == 0) throw new InvalidOperationException($"{label} 缺少注册 ID。");
        if (!item.TryGetProperty("settings", out var settings)) return new(id, null);
        if (settings.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{id} 的 settings 必须为对象。");
        return new(id, settings.Clone());
    }

    private static WorkflowConditionsDraft? ReadWorkflowConditions(JsonElement args)
    {
        if (!args.TryGetProperty("conditions", out var conditions)) return null;
        CheckWorkflowFields(conditions, "conditions", "mode", "groups");
        var mode = ReadConditionMode(conditions);
        var groups = new List<WorkflowConditionGroupDraft>();
        foreach (var group in ReadConditionArray(conditions, "groups"))
        {
            CheckWorkflowFields(group, "groups", "mode", "rules");
            var groupMode = ReadConditionMode(group);
            var rules = new List<WorkflowConditionDraft>();
            foreach (var rule in ReadConditionArray(group, "rules"))
            {
                CheckWorkflowFields(rule, "rules", "id", "settings", "reversed");
                var item = ReadWorkflowItem(rule, "rules");
                rules.Add(new(item.Id, item.Settings, OptionalBoolean(rule, "reversed") ?? false));
            }
            groups.Add(new(groupMode, rules));
        }
        return new(mode, groups);
    }

    private static JsonElement.ArrayEnumerator ReadConditionArray(JsonElement element, string field)
    {
        if (!element.TryGetProperty(field, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            throw new InvalidOperationException($"{field} 需要包含至少一个项目。");
        return array.EnumerateArray();
    }

    private static string ReadConditionMode(JsonElement element)
    {
        var mode = OptionalString(element, "mode");
        return mode is "all" or "any" ? mode : throw new InvalidOperationException("条件 mode 需为 all 或 any。");
    }

    private static void CheckWorkflowFields(JsonElement element, string label, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"{label} 必须为对象。");
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidOperationException($"{label} 不支持参数「{property.Name}」，请核对工具结构后重试。");
    }

    private async Task<string> ImportScheduleDraftAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(call.Arguments);
        var args = json.RootElement;
        var label = OptionalString(args, "label");
        var cycle = OptionalString(args, "cycle");
        if (label.Length is 0 or > 100 || cycle is not ("every" or "odd" or "even" or "unknown"))
            return Error("请注明课表日期或星期，并标出周次。");
        if (!args.TryGetProperty("lessons", out var rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() is < 1 or > 64)
            return Error("每个日期或星期的草稿需要 1 到 64 节课。");
        var applyDate = OptionalString(args, "apply_date");
        var date = default(DateTime);
        if (applyDate.Length > 0 && (!DateTime.TryParseExact(applyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date) || date < now().Date || date > now().Date.AddYears(1)))
            return Error("请提供从今天起一年内的有效录入日期（YYYY-MM-DD）。");
        var snapshot = applyDate.Length == 0 ? null : bridge.ReadScheduleImport(date);
        var createMissing = OptionalBoolean(args, "create_missing_subjects") == true;
        var knownSubjects = bridge.Subjects().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (lessons, warnings, newSubjects) = ReadScheduleRows(rows, knownSubjects,
            createMissing && snapshot != null, snapshot?.Lessons);
        if (cycle == "unknown" && snapshot == null) warnings.Add("单双周待确认。");
        var preview = $"{label} · {CycleLabel(cycle)}\n" + DescribeLessons(lessons);
        if (warnings.Count > 0) preview += "\n" + string.Join('\n', warnings);
        if (newSubjects.Count > 0) preview += "\n新增档案科目：" + string.Join('、', newSubjects);
        if (snapshot != null)
        {
            if (warnings.Count > 0 || !HasContinuousPeriods(lessons))
                return Serialize(new { status = "draft", preview, warnings, message = "录入前请修正草稿，确保节次从 1 开始且连续。" });
            var card = new AssistantApproval("schedule", $"录入 {applyDate} 临时课表",
                $"只替换 {applyDate} 的安排。\n{snapshot.Description}") { BeforeText = snapshot.Description, AfterText = preview };
            if (approve == null) return Error("当前没有可用的确认界面。");
            if (!await approve(card, ct).ConfigureAwait(false)) return Rejected("已取消课表录入。");
            ct.ThrowIfCancellationRequested();
            bridge.ApplyScheduleImport(date, snapshot, lessons, newSubjects.ToArray());
            return Serialize(new { status = "ok", date = applyDate,
                change = new AssistantClassIslandChange($"录入 {applyDate} 临时课表", "单日课表已保存。",
                    snapshot.Description, preview),
                message = $"已录入 {applyDate} 的临时课表，并通过宿主与磁盘核验。" });
        }
        return Serialize(new { status = "draft", label, cycle, lessons, warnings, preview,
            message = "课表草稿已生成，可在对话中校正日期、科目或时间。" });
    }

    private static (List<ScheduleImportLesson> Lessons, List<string> Warnings, HashSet<string> NewSubjects)
        ReadScheduleRows(JsonElement rows, HashSet<string> knownSubjects, bool createMissing,
            IReadOnlyList<ScheduleImportLesson>? existing = null)
    {
        var newSubjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lessons = new List<ScheduleImportLesson>();
        var warnings = new List<string>();
        var periods = new HashSet<int>();
        foreach (var row in rows.EnumerateArray())
        {
            var period = OptionalInt(row, "period", 0);
            if (period < 1 || !periods.Add(period))
                throw new InvalidOperationException("草稿中的节次应为不重复的正整数。");
            var subject = OptionalString(row, "subject");
            var start = OptionalString(row, "start");
            var end = OptionalString(row, "end");
            if (start.Length == 0 && end.Length == 0 && existing?.FirstOrDefault(item => item.Period == period) is { } slot)
                (start, end) = (slot.Start, slot.End);
            if (subject.Length > 100 || start.Length > 10 || end.Length > 10)
                throw new InvalidOperationException("草稿内容过长，请检查科目或时刻。");
            if (subject.Length == 0) warnings.Add($"第 {period} 节科目待确认。");
            else if (!knownSubjects.Contains(subject))
            {
                if (createMissing) newSubjects.Add(subject);
                else warnings.Add($"第 {period} 节「{subject}」未匹配档案科目。请核对名称，或明确是否新增科目。");
            }
            if (!ParseScheduleTime(start, out var begins) || !ParseScheduleTime(end, out var finishes) || finishes <= begins)
                warnings.Add($"第 {period} 节开始或结束时间待确认。");
            lessons.Add(new(period, subject, start, end));
        }
        lessons.Sort((left, right) => left.Period.CompareTo(right.Period));
        for (var i = 1; i < lessons.Count; i++)
            if (ParseScheduleTime(lessons[i - 1].End, out var previousEnd)
                && ParseScheduleTime(lessons[i].Start, out var currentStart) && currentStart < previousEnd)
                warnings.Add($"第 {lessons[i - 1].Period} 节与第 {lessons[i].Period} 节时段重叠或顺序颠倒。");
        return (lessons, warnings, newSubjects);
    }

    private static string DescribeLessons(IEnumerable<ScheduleImportLesson> lessons) => string.Join('\n', lessons.Select(row =>
        $"第 {row.Period} 节 · {Display(row.Subject)} · {Display(row.Start)}–{Display(row.End)}"));

    private static bool HasContinuousPeriods(IReadOnlyList<ScheduleImportLesson> lessons) =>
        lessons.Select(row => row.Period).SequenceEqual(Enumerable.Range(1, lessons.Count));

    private async Task<string> WriteDutyAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(call.Arguments);
        var args = json.RootElement;
        var group = OptionalString(args, "group");
        var day = OptionalInt(args, "day", 0);
        var slot = OptionalInt(args, "slot", 0);
        var project = OptionalString(args, "project");
        if (!args.EnumerateObject().Any())
        {
            var slots = bridge.DutySlots();
            return Serialize(new { status = "ok", slots, message = $"共找到 {slots.Count} 个可核对的值日时段。" });
        }
        if (group.Length == 0 || day <= 0 || slot <= 0 || project.Length == 0)
            return Error("请指定 DutyList 批次名称、轮换日编号、时段序号和值日项目。");
        var existing = bridge.ReadDutyEdit(group, day, slot, project);
        var before = $"{group} · 轮换第 {day} 天 · 时段 {slot}（{existing.Time}）\n{project} · {PeopleText(existing.People)}";
        if (!args.TryGetProperty("people", out var data))
            return Serialize(new { status = "ok", group, day, slot, project, people = existing.People, message = before });
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 3 ||
            data.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
            return Error("人员名单应包含 0 到 3 个姓名。");
        var people = data.EnumerateArray().Select(value => value.GetString()!.Trim()).ToArray();
        if (people.Any(name => name.Length is 0 or > 40) || people.Distinct(StringComparer.Ordinal).Count() != people.Length)
            return Error("人员姓名应为 1 到 40 字且不重复。");
        if (existing.People.Where(name => !string.IsNullOrWhiteSpace(name)).SequenceEqual(people))
            return Serialize(new { status = "unchanged", message = "名单已与目标一致。" });
        var detail = $"修改 DutyList 轮换设定。以后轮换到该批次、日期序号和时段时也会使用新名单。\n{before}";
        var card = new AssistantApproval("duty", "修改值日名单", detail)
        {
            BeforeText = PeopleText(existing.People), AfterText = PeopleText(people)
        };
        if (approve == null) return Error("当前没有可用的确认界面。");
        if (!await approve(card, ct).ConfigureAwait(false)) return Rejected("已取消值日写入。");
        ct.ThrowIfCancellationRequested();
        bridge.SaveDutyEdit(existing, people);
        return Serialize(new { status = "ok", group, day, slot, project, people,
            change = new AssistantClassIslandChange($"值日 · {group} · {project}", "轮换名单已保存。",
                PeopleText(existing.People), PeopleText(people)),
            message = $"DutyList「{project}」名单已保存并核验。" });
    }

    private static bool ParseScheduleTime(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    private static string CycleLabel(string value) => value switch { "every" => "每周", "odd" => "单周", "even" => "双周", _ => "周次待确认" };
    private static string Display(string value) => value.Length == 0 ? "待确认" : value;
    private static string PeopleText(IEnumerable<string> people)
    {
        var text = string.Join('、', people.Where(name => !string.IsNullOrWhiteSpace(name)));
        return text.Length == 0 ? "空名单" : text;
    }
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
    private static bool? OptionalBoolean(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidOperationException($"{name} 必须为布尔值。");
        return value.GetBoolean();
    }
}
