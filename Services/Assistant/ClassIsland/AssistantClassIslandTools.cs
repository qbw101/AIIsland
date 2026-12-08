using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// ClassIsland 联动工具：单日调课、值日查询、提醒增查、考试模式、配置解释与自动化开关。
/// 所有会改动宿主状态的操作都先出确认卡片，确认后执行并回读核验。
/// </summary>
internal sealed partial class AssistantClassIslandTools(
    Func<DateTime> now,
    Func<AssistantApproval, CancellationToken, Task<bool>>? approve,
    IClassIslandBridge bridge)
{
    internal const string SetDayPlanTool = "schedule_set_day";
    internal const string DutyTool = "duty_get";
    internal const string ReminderCreateTool = "reminder_create";
    internal const string ReminderListTool = "reminder_list";
    internal const string ExamModeTool = "exam_mode_set";
    internal const string ConfigTool = "config_get";
    internal const string AutomationListTool = "automation_list";
    internal const string AutomationToggleTool = "automation_set_enabled";

    internal static bool IsWriteTool(string tool) => IsEditingTool(tool)
        || tool is SetDayPlanTool or ReminderCreateTool or ExamModeTool or AutomationToggleTool;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal static IReadOnlyList<AssistantToolDefinition> Definitions { get; } =
    [
        new(SetDayPlanTool,
            "只改某一天用哪张课表（单日调课/换课），不影响其他日期。不传 plan 会列出可用课表与当天当前安排；"
            + "plan 传「自动」会撤销该日期的临时调整。写入前弹出确认卡片，确认后回读核验。",
            Schema("""
            {"date":{"type":"string","description":"日期，YYYY-MM-DD，也接受今天/明天/后天"},
             "plan":{"type":"string","description":"目标课表名称；不传则只查询，填「自动」清除单日调整"},
             "purpose":{"type":"string","description":"调课原因，显示在确认卡片里"}}
            """, ["date"])),
        new(DutyTool,
            "查询指定日期的值日安排。DutyIsland 按其 Config.json 的轮换规则或课表附加设置精确推算该日期使用的值日表，"
            + "返回值日表名称、取用方式、逐任务名称与人员；DutyList 支持指定日期；ExtraIsland 提供当前安排。",
            Schema("""
            {"date":{"type":"string","description":"查询日期，YYYY-MM-DD，省略为当前业务日期"}}
            """, [])),
        new(ReminderCreateTool,
            "创建自定义提醒。type=once 需要 datetime（YYYY-MM-DD HH:mm）；type=daily 需要 time（HH:mm）；"
            + "type=subject 需要 subject 和 minutes_before（每节该科目课前多少分钟提醒）。创建前弹出确认卡片。",
            Schema("""
            {"type":{"type":"string","enum":["once","daily","subject"]},
             "content":{"type":"string","description":"提醒内容，例如：带数学作业本"},
             "datetime":{"type":"string","description":"一次性提醒时间，YYYY-MM-DD HH:mm"},
             "time":{"type":"string","description":"每日重复时间，HH:mm"},
             "subject":{"type":"string","description":"关联科目名称，例如：数学"},
             "minutes_before":{"type":"integer","minimum":0,"maximum":120,"description":"课前提前分钟数，默认 3"}}
            """, ["type", "content"])),
        new(ReminderListTool,
            "列出现有的自定义提醒（时间、内容、是否启用）。",
            Schema("{}", [])),
        new(ExamModeTool,
            "开启或关闭考试模式（本机考试仪表盘服务）。操作前弹出确认卡片，确认后返回实际运行状态。",
            Schema("""
            {"enabled":{"type":"boolean"},
             "purpose":{"type":"string","description":"本次切换原因，显示在确认卡片里"}}
            """, ["enabled"])),
        new(ConfigTool,
            "查询当前配置概况及实际文件地址，包括 ClassIsland 设置、当前档案、当前自动化和 AIIsland Skill 目录。密钥只报告是否已填写。",
            Schema("{}", [])),
        new(AutomationListTool,
            "列出 ClassIsland 自动化规则及已注册的动作、触发器和条件。传 action_id、trigger_id 或 condition_id 中的一项查询其参数示例。科目和时间状态条件还会返回可填入参数的选项 ID。",
            Schema("""{"action_id":{"type":"string"},"trigger_id":{"type":"string"},"condition_id":{"type":"string"}}""", [])),
        new(AutomationToggleTool,
            "启用或停用一条已有的自动化规则（按名称精确匹配）。不会新建或删除规则，操作前弹出确认卡片。",
            Schema("""
            {"name":{"type":"string","description":"自动化规则名称"},
             "enabled":{"type":"boolean"}}
            """, ["name", "enabled"]))
    ];

    internal IReadOnlyList<AssistantToolRegistration> Tools() =>
        Definitions.Concat(EditingDefinitions).Select(definition => new AssistantToolRegistration(definition, ExecuteAsync)).ToArray();

    private async Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            // 只有课表工具依赖档案服务；提醒、考试模式与自动化在课表未就绪时仍然可用。
            if (call.Name == SetDayPlanTool && bridge.UnavailableReason is { } unavailable)
                return Error(unavailable);
            return call.Name switch
            {
                SetDayPlanTool => await SetDayPlanAsync(call, ct).ConfigureAwait(false),
                DutyTool => ReadDuty(call),
                ReminderCreateTool => await CreateReminderAsync(call, ct).ConfigureAwait(false),
                ReminderListTool => ListReminders(),
                ExamModeTool => await SetExamModeAsync(call, ct).ConfigureAwait(false),
                ConfigTool => ReadConfig(),
                AutomationListTool => ListAutomations(call),
                AutomationToggleTool => await ToggleAutomationAsync(call, ct).ConfigureAwait(false),
                SettingsTool => await EditSettingAsync(call, ct).ConfigureAwait(false),
                WorkflowTool => await EditWorkflowAsync(call, ct).ConfigureAwait(false),
                ScheduleImportTool => await ImportScheduleDraftAsync(call, ct).ConfigureAwait(false),
                ScheduleRecurringTool => await SaveRecurringScheduleAsync(call, ct).ConfigureAwait(false),
                DutyWriteTool => await WriteDutyAsync(call, ct).ConfigureAwait(false),
                _ => Error("未知的 ClassIsland 工具。")
            };
        }
        catch (JsonException) { return Error("参数不是有效的 JSON 对象。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Reflection.TargetInvocationException)
        {
            var reason = ex is System.Reflection.TargetInvocationException { InnerException: { } inner }
                ? inner.Message : ex.Message;
            Logger.Warn($"ClassIsland 助手操作 {call.Name} 失败：{reason}");
            return Error($"ClassIsland 保存或回读失败：{reason}");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        { return Error(ex.Message); }
        catch (NotSupportedException ex)
        {
            Logger.Warn($"ClassIsland 助手操作 {call.Name} 不兼容：{ex.Message}");
            return Error($"当前 ClassIsland 的配置格式无法完成这项操作。{ex.Message}");
        }
    }

    /// <summary>单日调课：查询可用课表 → 确认 → 写入 → 回读核验。</summary>
    private async Task<string> SetDayPlanAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var args = document.RootElement;
        if (args.ValueKind != JsonValueKind.Object) return Error("参数应为 JSON 对象。");
        if (OptionalString(args, "date").Length == 0) return Error("请指定要调整课表的日期。");
        if (!TryParseDate(args, out var date, out var dateError)) return Error(dateError!);
        var requested = OptionalString(args, "plan");
        var purpose = OptionalString(args, "purpose");
        var plans = bridge.Plans();
        var before = bridge.OrderedPlanName(date);

        if (requested.Length == 0)
            return Serialize(new
            {
                status = "plans", date = Date(date), current = before,
                plans = plans.Select(plan => new { name = plan.Name, id = plan.Id }).ToArray(),
                message = plans.Count == 0
                    ? "当前档案没有可用课表。"
                    : $"该日期{(before == null ? "当前按周期自动安排" : $"已被单日调整为「{before}」")}，可改用上面任一张课表。"
            });

        var clear = requested is "自动" or "默认" or "按周期" or "恢复" or "无";
        ClassPlanOption? target = null;
        if (!clear)
        {
            var exact = plans.Where(plan => string.Equals(plan.Name, requested,
                StringComparison.CurrentCultureIgnoreCase)).ToArray();
            var matches = exact.Length > 0
                ? exact
                : plans.Where(plan => plan.Name.Contains(requested, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            if (matches.Length != 1)
                return Serialize(new
                {
                    status = "needs_plan", date = Date(date),
                    candidates = matches.Select(plan => plan.Name).ToArray(),
                    all = plans.Select(plan => plan.Name).ToArray(),
                    message = matches.Length == 0
                        ? $"没有找到名为「{requested}」的课表，请从可用课表里选一个。"
                        : $"「{requested}」匹配到多张课表，请给出更完整的名称。"
                });
            target = matches[0];
        }

        if (clear && before == null) return Unchanged(date, null, "该日期本来就没有单日调整。");
        if (!clear && before != null && string.Equals(target!.Name, before, StringComparison.CurrentCultureIgnoreCase))
            return Unchanged(date, before, "该日期已经是这张课表。");

        var snapshot = bridge.ReadScheduleImport(date);
        var after = clear ? "按周期自动" : target!.Name;
        var detail = string.Join('\n',
            snapshot.Description,
            $"新安排：{after}",
            string.IsNullOrWhiteSpace(purpose) ? "" : "原因：" + purpose).TrimEnd('\n');
        if (approve == null) return Error("当前没有可用的确认界面，本次调课未执行。");
        if (!await approve(new AssistantApproval("schedule", $"调整课表 · {date:MM月dd日}", detail), ct)
                .ConfigureAwait(false))
            return Rejected("用户取消了这次调课，课表没有变化。不要重复提交；先确认目标日期和课表。");

        ct.ThrowIfCancellationRequested();
        var currentSchedule = bridge.ReadScheduleImport(date);
        if (!ReferenceEquals(snapshot.Profile, currentSchedule.Profile) || !Equals(snapshot.Baseline, currentSchedule.Baseline))
            return Error("该日期的实际课表在确认前已变化，请重新预览。");
        if (!string.Equals(before, bridge.OrderedPlanName(date), StringComparison.Ordinal) ||
            (target != null && !bridge.Plans().Contains(target)))
            return Error("课表在确认前已变化，请重新预览。");
        if (bridge.SetOrderedPlan(date, clear ? null : target!.Id) is { } failure) return Error(failure);
        return Serialize(new
        {
            status = "ok", date = Date(date), before, after,
            message = $"已把 {date:yyyy-MM-dd} 调整为「{after}」，回读核验通过。",
            change = new AssistantClassIslandChange($"调整 {Date(date)} 课表", "单日课表已保存。",
                snapshot.Description, after),
            undo = before == null ? "如需恢复按周期排课，将 plan 填「自动」。"
                : $"原先的单日安排是「{before}」。如需恢复，请核对该课表仍存在。"
        });
    }

    private string ReadDuty(AssistantToolCall call)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        if (!TryParseDate(document.RootElement, out var date, out var dateError)) return Error(dateError!);
        var duty = bridge.ReadDuty(date);
        if (duty == null)
            return Serialize(new
            {
                status = "unavailable", date = Date(date),
                message = date.Date == now().Date
                    ? "没有读取到值日安排。请检查 DutyList、DutyIsland 或 ExtraIsland 是否已安装、授权并配置。"
                    : "该日期没有可解析的值日安排。指定日期查询依赖 DutyIsland 的轮换/课表附加设置，或 DutyList 的批次配置。"
            });
        var jobs = duty.Jobs.Select(job => new { name = job.Name, workers = job.Workers }).ToArray();
        var summary = duty.Jobs.Count > 0
            ? string.Join("；", duty.Jobs.Select(job =>
                $"{job.Name}：{(job.Workers.Count == 0 ? "未安排" : string.Join("、", job.Workers))}"))
            : duty.Students.Count == 0 ? "该日期没有值日人员安排。" : $"值日生：{string.Join("、", duty.Students)}";
        return Serialize(new
        {
            status = "ok", date = Date(date), source = duty.Source,
            plan = duty.PlanName, mode = duty.Mode,
            students = duty.Students, projects = duty.Projects, jobs,
            message = $"{Date(date)} · {duty.PlanName}{(duty.Mode.Length == 0 ? "" : $"（{duty.Mode}）")}——{summary}"
        });
    }

    private async Task<string> CreateReminderAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var args = document.RootElement;
        var type = OptionalString(args, "type");
        var content = OptionalString(args, "content");
        if (type is not ("once" or "daily" or "subject")) return Error("type 只能是 once、daily 或 subject。");
        if (content.Length is 0 or > 200) return Error("提醒内容需要 1 到 200 个字符。");

        DateTime? fixedTime = null;
        string? subject = null;
        var minutes = Math.Clamp(OptionalInt(args, "minutes_before", 3), 0, 120);
        string label;
        if (type == "once")
        {
            if (!DateTime.TryParseExact(OptionalString(args, "datetime"), "yyyy-MM-dd HH:mm",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return Error("一次性提醒需要 datetime，格式 yyyy-MM-dd HH:mm。");
            if (parsed <= now()) return Error("提醒时间已经过去，请给出将来的时间。");
            fixedTime = parsed;
            label = parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        else if (type == "daily")
        {
            if (!TimeOnly.TryParseExact(OptionalString(args, "time"), "HH:mm",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return Error("每日提醒需要 time，格式 HH:mm。");
            fixedTime = new DateTime(2000, 1, 1, time.Hour, time.Minute, 0);
            label = "每天 " + time.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        else
        {
            subject = OptionalString(args, "subject").Trim().TrimEnd('课');
            if (subject.Length is 0 or > 20) return Error("科目关联提醒需要 subject（1 到 20 个字符）。");
            label = $"每节{subject}课前 {minutes} 分钟";
        }

        var detail = string.Join('\n',
            "触发：" + label,
            "内容：" + content,
            "创建后可在 ClassIsland 的 AIIsland 通知设置里修改或删除。").TrimEnd('\n');
        if (approve == null) return Error("当前没有可用的确认界面，提醒未创建。");
        if (!await approve(new AssistantApproval("reminder", "新建提醒 · " + label, detail), ct)
                .ConfigureAwait(false))
            return Rejected("用户取消了这次提醒创建，没有写入任何设置。");

        ct.ThrowIfCancellationRequested();
        if (type == "once" && fixedTime <= now()) return Error("确认时提醒时间已过去，请重新选择时间。");
        var draft = new ReminderDraft(type, content, fixedTime, subject, minutes);
        if (bridge.AddReminder(draft) is { } failure) return Error(failure);
        return Serialize(new
        {
            status = "ok", type, label, content,
            message = $"已创建提醒：{label} · {content}。",
            change = new AssistantClassIslandChange("新建提醒", "提醒已保存。", null, $"触发：{label}\n内容：{content}")
        });
    }

    private string ListReminders()
    {
        var reminders = bridge.Reminders();
        return Serialize(new
        {
            status = "ok",
            reminders = reminders.Select(reminder => new
            {
                id = reminder.Id, label = reminder.Label, content = reminder.Content, enabled = reminder.Enabled
            }).ToArray(),
            message = reminders.Count == 0 ? "当前没有自定义提醒。" : $"共 {reminders.Count} 条自定义提醒。"
        });
    }

    private async Task<string> SetExamModeAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var args = document.RootElement;
        if (!args.TryGetProperty("enabled", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Error("需要 enabled 布尔值。");
        var enabled = value.GetBoolean();
        if (bridge.ExamModeRunning == enabled)
            return Serialize(new
            {
                status = "unchanged", running = enabled,
                message = enabled ? "考试模式已经在运行。" : "考试模式本来就没有运行。"
            });

        var purpose = OptionalString(args, "purpose");
        var detail = string.Join('\n',
            enabled ? "会启动本机考试仪表盘服务，并按考试课表触发考前提醒、结束提示和听力播放。" : "会停止考试仪表盘服务，考试提醒随之停止。",
            string.IsNullOrWhiteSpace(purpose) ? "" : "原因：" + purpose).TrimEnd('\n');
        if (approve == null) return Error("当前没有可用的确认界面，考试模式未切换。");
        if (!await approve(new AssistantApproval("exam", enabled ? "开启考试模式" : "关闭考试模式", detail), ct)
                .ConfigureAwait(false))
            return Rejected("用户取消了这次切换，考试模式保持不变。");

        ct.ThrowIfCancellationRequested();
        if (await bridge.SetExamModeAsync(enabled, ct).ConfigureAwait(false) is { } failure) return Error(failure);
        return Serialize(new
        {
            status = "ok", running = bridge.ExamModeRunning,
            message = enabled ? "考试模式已开启，仪表盘在浏览器中查看。" : "考试模式已关闭。",
            change = new AssistantClassIslandChange("考试模式", "考试模式已切换。",
                enabled ? "关闭" : "开启", bridge.ExamModeRunning ? "开启" : "关闭")
        });
    }

    private string ReadConfig()
    {
        var summary = bridge.Config();
        return Serialize(new
        {
            status = "ok", ai = summary.Ai, classisland = summary.ClassIsland, reminders = summary.Reminders,
            paths = ClassIslandHostSettings.ConfigPaths()
        });
    }

    private string ListAutomations(AssistantToolCall call)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var actionId = OptionalString(document.RootElement, "action_id");
        var triggerId = OptionalString(document.RootElement, "trigger_id");
        var conditionId = OptionalString(document.RootElement, "condition_id");
        if (conditionId.Length > 0)
        {
            if (actionId.Length > 0 || triggerId.Length > 0) return Error("每次查询一个动作、触发器或条件。");
            return Serialize(new { status = "ok", id = conditionId, settings = bridge.AutomationConditionSettings(conditionId),
                options = bridge.AutomationConditionOptions(conditionId) });
        }
        if (actionId.Length > 0 || triggerId.Length > 0)
        {
            if (actionId.Length > 0 && triggerId.Length > 0) return Error("每次查询一个动作或触发器。");
            var id = actionId.Length > 0 ? actionId : triggerId;
            return Serialize(new { status = "ok", id, settings = bridge.AutomationSettings(id, triggerId.Length > 0) });
        }
        var automations = bridge.Automations();
        return Serialize(new
        {
            status = "ok",
            automations = automations.Select(item => new
            {
                name = item.Name, enabled = item.Enabled, triggers = item.Triggers, actions = item.ActionCount,
                action_ids = item.ActionIds, trigger_ids = item.TriggerIds
            }).ToArray(),
            available_actions = bridge.AutomationActions(),
            available_triggers = bridge.AutomationTriggers(),
            available_conditions = bridge.AutomationConditions(),
            message = automations.Count == 0 ? "当前没有自动化规则。" : $"共 {automations.Count} 条自动化规则。"
        });
    }

    private async Task<string> ToggleAutomationAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var args = document.RootElement;
        var name = OptionalString(args, "name");
        if (name.Length == 0) return Error("需要提供自动化规则名称。");
        if (!args.TryGetProperty("enabled", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Error("需要 enabled 布尔值。");
        var enabled = value.GetBoolean();

        var matches = bridge.Automations()
            .Where(item => string.Equals(item.Name, name, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (matches.Length == 0) return Error($"未找到名为「{name}」的自动化规则。");
        if (matches.Length > 1) return Error("存在同名规则，请先在 ClassIsland 中区分名称。");
        var existing = matches[0];
        if (existing.Enabled == enabled)
            return Serialize(new
            {
                status = "unchanged", name = existing.Name, enabled,
                message = $"规则「{existing.Name}」已经是{(enabled ? "启用" : "停用")}状态。"
            });

        var detail = string.Join('\n',
            $"规则：{existing.Name}",
            $"触发器：{(existing.Triggers.Count == 0 ? "未设置" : string.Join('、', existing.Triggers))}",
            $"动作：{existing.ActionCount} 个",
            enabled ? "确认后该规则会恢复自动触发。" : "确认后该规则不再自动触发，已有记录保留。");
        if (approve == null) return Error("当前没有可用的确认界面，规则未修改。");
        if (!await approve(new AssistantApproval("automation",
                $"{(enabled ? "启用" : "停用")}自动化 · {existing.Name}", detail), ct).ConfigureAwait(false))
            return Rejected("用户取消了这次修改，自动化规则保持不变。");

        ct.ThrowIfCancellationRequested();
        var current = bridge.Automations().Where(item => string.Equals(item.Name, existing.Name,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (current.Length != 1 || current[0].Enabled != existing.Enabled ||
            current[0].ActionCount != existing.ActionCount || !current[0].Triggers.SequenceEqual(existing.Triggers))
            return Error("自动化规则在确认前已变化，请重新预览。");
        var path = ClassIslandHostSettings.ConfigPaths().GetValueOrDefault("ClassIsland 当前自动化");
        if (bridge.SetAutomationEnabled(existing.Name, enabled) is { } failure) return Error(failure);
        return Serialize(new
        {
            status = "ok", name = existing.Name, enabled,
            message = $"规则「{existing.Name}」已{(enabled ? "启用" : "停用")}。",
            change = new AssistantClassIslandChange(existing.Name, "自动化规则状态已保存。",
                existing.Enabled ? "启用" : "停用", enabled ? "启用" : "停用",
                path)
        });
    }

    private bool TryParseDate(JsonElement args, out DateTime date, out string? error)
    {
        date = now().Date;
        error = null;
        var text = OptionalString(args, "date");
        if (text.Length == 0) return true;
        if (text is "今天" or "明天" or "后天" or "大后天")
        {
            date = date.AddDays(text switch { "明天" => 1, "后天" => 2, "大后天" => 3, _ => 0 });
            return true;
        }
        if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            error = "日期格式应为 YYYY-MM-DD。";
            return false;
        }
        date = date.Date;
        if (Math.Abs((date - now().Date).TotalDays) > 366)
        {
            error = "日期超出一年范围，请确认年份。";
            return false;
        }
        return true;
    }

    private static string Date(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>「工具过程」折叠区里的结果摘要：优先用工具自己写好的说明。</summary>
    internal static string DescribeResult(string tool, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return json;
            if (tool == ConfigTool)
                return string.Join("\n\n", new[] { "ai", "classisland", "reminders" }
                    .Select(key => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
                    .Where(text => !string.IsNullOrWhiteSpace(text)));
            if (tool == ScheduleImportTool && root.TryGetProperty("preview", out var preview))
                return preview.GetString() ?? "";
            if (root.TryGetProperty("message", out var message))
                return message.GetString() ?? "已完成。";
            return "已完成。";
        }
        catch (JsonException) { return json; }
    }

    private static string Unchanged(DateTime date, string? plan, string message)
        => Serialize(new { status = "unchanged", date = Date(date), current = plan, message });

    private static string Rejected(string message) => Serialize(new { status = "rejected", message });
    private static string Error(string message) => Serialize(new { status = "error", message });
    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    private static JsonElement Schema(string properties, string[] required)
        => JsonSerializer.Deserialize<JsonElement>(
            $$"""{"type":"object","properties":{{properties}},"required":[{{string.Join(',', required.Select(name => '"' + name + '"'))}}],"additionalProperties":false}""");

    private static string OptionalString(JsonElement args, string name)
        => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim()
            : "";

    private static int OptionalInt(JsonElement args, string name, int fallback)
        => args.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : fallback;
}
