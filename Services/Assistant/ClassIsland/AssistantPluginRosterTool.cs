using System.Globalization;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record PluginRosterEntry(string Name, DateOnly? Birthday = null, string? ClassName = null,
    string? Remark = null, string? RawBirthday = null);
internal sealed record DutyIslandProject(Guid PlanId, Guid TemplateId, Guid JobId, string TemplateName, int WorkerCount,
    bool IsCurrent, bool HasAssignment);
internal sealed record DutyIslandRollSlot(int Position, Guid PlanId, string? PlanName, bool HasDutyPlan);
internal sealed record DutyIslandRollingSummary(int? CurrentPosition, DateOnly LastChangedDate, int Days, bool SkipWeekend,
    bool RollOnUnopenDay, DutyIslandRollSlot[] Slots);
internal sealed record DutyIslandRosterCatalog(string Mode, Guid? CurrentPlanId, string? CurrentPlanName,
    DutyIslandRollingSummary? Rolling, PluginRosterTarget[] Projects);
internal sealed record PluginRosterTarget(string Id, string Label, DutyIslandProject? Project = null);
internal sealed record PluginRosterSnapshot(string Target, string Label, string Path, PluginRosterEntry[] Entries,
    object Source, string? FileDigest, DutyIslandProject? Project = null);
internal sealed record DutyIslandOption(string Key, string Label, object Value, string Path, object Owner, string? FileDigest);

internal interface IAssistantPluginRoster
{
    DutyIslandRosterCatalog DutyIslandCatalog();
    DutyIslandOption ReadDutyIslandOption(string key) => throw new NotSupportedException();
    void SaveDutyIslandOption(DutyIslandOption before, object after, CancellationToken ct) => throw new NotSupportedException();
    PluginRosterSnapshot Read(string plugin, string target);
    void Save(string plugin, PluginRosterSnapshot before, PluginRosterEntry[] after, string operation, int index, CancellationToken ct);
}

internal sealed class AssistantPluginRosterTool(IAssistantPluginRoster roster,
    Func<AssistantApproval, CancellationToken, Task<bool>> approve)
{
    internal const string Name = "classisland_plugin_roster";
    private static readonly AssistantToolDefinition Definition = new(Name,
        "读取和修改已授权的 ExtraIsland、DutyIsland 和 BirthdayIsland 名单。DutyIsland 可用 scope=current 查询生效表，使用实际项目 ID 改名单；configure 可调整 DutyIsland 的来源模式或轮换选项。名单操作支持 list、add、edit、remove，两个值日插件还支持 replace。DutyList 使用 duty_set。",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"plugin":{"type":"string","enum":["extraisland","dutyisland","birthdayisland"]},"target":{"type":"string","description":"DutyIsland 项目 ID，先使用 list 获取。"},"scope":{"type":"string","enum":["current","all"],"description":"DutyIsland 当前生效表或全部表。给 current 可防止修改脱离当前表的目标。"},"operation":{"type":"string","enum":["list","add","edit","remove","replace","configure"]},"field":{"type":"string","enum":["mode","roll_days","skip_weekend","roll_on_unopen_day"],"description":"configure 只适用 DutyIsland，省略 value 可查询该字段。"},"value":{"type":["string","integer","boolean"],"description":"mode 值为 attached_settings 或 auto_rolling；roll_days 为正整数，其余使用布尔值。"},"index":{"type":"integer","minimum":1,"description":"edit 和 remove 使用 list 返回的一基序号。"},"name":{"type":"string"},"birthday":{"type":"string","description":"YYYY-MM-DD 或 MM-DD，仅生日插件。"},"class_name":{"type":"string"},"remark":{"type":"string"},"people":{"type":"array","items":{"type":"string"},"description":"replace 时传入完整值日名单。"}},"required":["plugin"],"additionalProperties":false}
        """));

    internal AssistantToolRegistration Registration => new(Definition, ExecuteAsync);

    private async Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(call.Arguments);
            var args = document.RootElement;
            var plugin = Text(args, "plugin") ?? "";
            var operation = Text(args, "operation") ?? "list";
            var target = Text(args, "target") ?? "";
            var scope = Text(args, "scope") ?? "all";
            if (plugin is not ("extraisland" or "dutyisland" or "birthdayisland"))
                throw new InvalidOperationException("请选择 ExtraIsland、DutyIsland 或 BirthdayIsland。");
            if (operation == "configure" && plugin == "dutyisland") return await ConfigureDutyIslandAsync(args, ct).ConfigureAwait(false);
            if (scope is not ("current" or "all")) throw new InvalidOperationException("scope 应为 current 或 all。");
            if (target.Length == 0 && plugin == "dutyisland")
            {
                if (operation != "list") throw new InvalidOperationException("请先列出项目并选择 DutyIsland 项目 ID。");
                var catalog = roster.DutyIslandCatalog();
                var targets = scope == "current" ? catalog.Projects.Where(item => item.Project?.IsCurrent == true).ToArray() : catalog.Projects;
                return Wire(new { status = "ok", catalog.Mode, catalog.CurrentPlanId, catalog.CurrentPlanName, catalog.Rolling, targets,
                    message = catalog.CurrentPlanId == null && scope == "current" ? "DutyIsland 当前没有生效的值日表。"
                        : $"找到 {targets.Length} 个 DutyIsland 值日表项目。" });
            }
            var before = roster.Read(plugin, target);
            if (scope == "current" && before.Project is { IsCurrent: false })
                throw new InvalidOperationException("该项目不在目前生效的值日表中，请重新读取当前项目。");
            if (operation == "list")
                return Wire(new { status = "ok", target = before.Target, label = before.Label, count = before.Entries.Length,
                    before.Project,
                    people = before.Entries.Select((entry, i) => new { index = i + 1, entry.Name, entry.Birthday, entry.RawBirthday, entry.ClassName, entry.Remark }),
                    message = $"{before.Label} · {before.Entries.Length} 人" });

            var index = -1;
            if (operation is "edit" or "remove")
            {
                if (!args.TryGetProperty("index", out var row) || !row.TryGetInt32(out var number) || number < 1 || number > before.Entries.Length)
                    throw new InvalidOperationException("请先读取名单，并提供有效的人员序号。");
                index = number - 1;
            }
            var people = new List<PluginRosterEntry>(before.Entries);
            switch (operation)
            {
                case "add": people.Add(Person(args, plugin, null)); break;
                case "edit": people[index] = Person(args, plugin, people[index]); break;
                case "remove": people.RemoveAt(index); break;
                case "replace" when plugin != "birthdayisland":
                    if (!args.TryGetProperty("people", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 1000)
                        throw new InvalidOperationException("请提供完整的值日名单，最多 1000 人。");
                    people = data.EnumerateArray().Select(value => new PluginRosterEntry(PersonName(value.GetString()))).ToList();
                    break;
                default: throw new InvalidOperationException("当前插件不支持该操作。");
            }
            if (people.SequenceEqual(before.Entries)) return Wire(new { status = "unchanged", message = "名单已与目标一致。" });
            var after = people.ToArray();
            var (oldText, newText) = operation switch
            {
                "add" => ("无此记录", Display(after[^1])),
                "edit" => (Display(before.Entries[index]), Display(after[index])),
                "remove" => (Display(before.Entries[index]), "记录已移除"),
                _ => (DisplayList(before.Entries), DisplayList(after))
            };
            var detail = before.Project is { } project
                ? $"{(project.IsCurrent ? "当前生效的值日表" : "当前未生效的值日表")} · 模板「{project.TemplateName}」· 计划人数 {project.WorkerCount}。"
                : plugin == "extraisland" ? "更改会影响 ExtraIsland 此后的值日轮换。" : "将通过插件保存并回读核验。";
            if (!await approve(new AssistantApproval("plugin_settings", before.Label, detail, before.Path)
                { BeforeText = oldText, AfterText = newText }, ct).ConfigureAwait(false))
                return Wire(new { status = "rejected", message = "已取消名单修改。" });
            ct.ThrowIfCancellationRequested();
            roster.Save(plugin, before, after, operation, index, ct);
            return Wire(new { status = "ok", message = "名单已保存并回读核验。", change = new AssistantClassIslandChange(
                before.Label, $"{before.Entries.Length} → {after.Length} 人 · 已保存并核验", oldText, newText, before.Path) });
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return Wire(new { status = "error", message = ex is JsonException ? "名单参数或配置格式无效。" : ex.Message }); }
        catch (System.Reflection.TargetInvocationException)
        { return Wire(new { status = "error", message = "插件保存或刷新失败，请在插件设置中核对当前名单。" }); }
    }

    private async Task<string> ConfigureDutyIslandAsync(JsonElement args, CancellationToken ct)
    {
        var option = roster.ReadDutyIslandOption(Text(args, "field") ?? "");
        if (!args.TryGetProperty("value", out var value))
            return Wire(new { status = "ok", field = option.Key, option.Label, option.Value, message = $"当前{option.Label}为 {OptionLabel(option.Value)}。" });
        object after = option.Key switch
        {
            "mode" when value.ValueKind == JsonValueKind.String && value.GetString() is "attached_settings" or "auto_rolling" => value.GetString()!,
            "roll_days" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var days) && days > 0 => days,
            "skip_weekend" or "roll_on_unopen_day" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
            _ => throw new InvalidOperationException("新值不符合 DutyIsland 的字段类型或范围。")
        };
        if (Equals(after, option.Value)) return Wire(new { status = "unchanged", message = "已是该设置值。" });
        var title = $"DutyIsland · {option.Label}";
        var beforeText = OptionLabel(option.Value);
        var afterText = OptionLabel(after);
        if (!await approve(new AssistantApproval("plugin_settings", title, "通过 DutyIsland 保存此设置并刷新当前值日表。", option.Path)
            { BeforeText = beforeText, AfterText = afterText }, ct).ConfigureAwait(false))
            return Wire(new { status = "rejected", message = "已取消修改 DutyIsland 设置。" });
        ct.ThrowIfCancellationRequested();
        roster.SaveDutyIslandOption(option, after, ct);
        return Wire(new { status = "ok", field = option.Key, value = after, message = "DutyIsland 设置已保存并回读核验。",
            change = new AssistantClassIslandChange(title, "设置已保存并核验。", beforeText, afterText, option.Path) });
    }

    private static string OptionLabel(object value) => value switch
    {
        "attached_settings" => "按课表附加设置",
        "auto_rolling" => "自动轮换",
        bool enabled => enabled ? "开启" : "关闭",
        int days => $"{days} 天",
        _ => value.ToString() ?? ""
    };

    private static PluginRosterEntry Person(JsonElement args, string plugin, PluginRosterEntry? before)
    {
        var name = PersonName(Text(args, "name") ?? before?.Name);
        if (plugin != "birthdayisland") return new(name);
        var date = before?.Birthday;
        var raw = Text(args, "birthday");
        if (raw != null)
        {
            var full = raw.Length == 5 ? "2000-" + raw : raw;
            if (!DateOnly.TryParseExact(full, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new InvalidOperationException("生日必须是有效的 YYYY-MM-DD 或 MM-DD。");
            date = parsed;
        }
        if (date == null) throw new InvalidOperationException("添加生日记录时需要提供生日。");
        return new(name, date, Text(args, "class_name") ?? before?.ClassName, Text(args, "remark") ?? before?.Remark,
            raw ?? before?.RawBirthday);
    }

    private static string PersonName(string? name) => name?.Trim() is { Length: > 0 and <= 80 } text && !text.Any(char.IsControl)
        ? text : throw new InvalidOperationException("姓名须为 1 至 80 字，且不含控制字符。");

    private static string? Text(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 500 } text)
            throw new InvalidOperationException($"{name} 必须为有效文本，最多 500 字。");
        return text.Trim();
    }

    private static string Display(PluginRosterEntry entry) => entry.Birthday is not { } birthday ? entry.Name
        : string.Join(" · ", new[] { entry.Name, string.IsNullOrEmpty(entry.RawBirthday) ? birthday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : entry.RawBirthday,
            entry.ClassName, entry.Remark }.Where(value => !string.IsNullOrEmpty(value)));
    private static string DisplayList(IEnumerable<PluginRosterEntry> entries) => string.Join('\n', entries.Select(Display).DefaultIfEmpty("空名单"));

    private static string Wire<T>(T result) => JsonSerializer.Serialize(result, AgentWireMessage.Json);
}
