using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

public sealed record AssistantClassIslandChange(string Title, string Summary, string? Before, string After, string? Path = null);

/// <summary>Display-only model output and tool activity; never used as model instructions.</summary>
public sealed record AssistantRunDetails(string Reasoning = "", string SearchLog = "")
{
    public const int ReasoningLimit = 60_000;
    public const int SearchLogLimit = 40_000;
    internal const int ChangeLimit = 32;
    private const int ChangeTextLimit = 12_000;
    private const string Truncated = "\n…（显示内容已截断）";
    public AssistantClassIslandChange[]? Changes { get; init; }

    public AssistantRunDetails Apply(AssistantAgentEvent update) => update.Kind switch
    {
        "reasoning" => this with { Reasoning = Append(Reasoning, update.Text, ReasoningLimit) },
        "tool" => this with { SearchLog = Append(SearchLog,
            $"{Separator(SearchLog)}{ToolLabel(update.Tool)} · 开始\n{Limit(update.Query, 2000)}", SearchLogLimit) },
        "tool_result" => ApplyToolResult(update),
        "tool_error" => this with { SearchLog = Append(SearchLog,
            $"\n{ToolLabel(update.Tool)} · 未完成\n{Limit(update.Text, 1000)}", SearchLogLimit) },
        _ => this
    };

    private AssistantRunDetails ApplyToolResult(AssistantAgentEvent update)
    {
        var details = this with { SearchLog = Append(SearchLog,
            $"\n{ToolLabel(update.Tool)} · 工具返回\n{Limit(ResultText(update), 6000)}", SearchLogLimit) };
        if (!AssistantClassIslandTools.IsWriteTool(update.Tool) && update.Tool is not (AssistantPluginRosterTool.Name
                or AssistantAiIslandSettingsTool.Name or AssistantInstalledPluginConfigTool.Name or AssistantWorkspaceService.PluginConfigEditTool or AssistantWorkspaceService.PluginConfigOpenTool)) return details;
        try
        {
            using var document = JsonDocument.Parse(update.Text);
            var result = document.RootElement;
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String || status.GetString() != "ok"
                || !result.TryGetProperty("change", out var entry)
                || entry.Deserialize<AssistantClassIslandChange>(AgentWireMessage.Json) is not { } change
                || string.IsNullOrWhiteSpace(change.Title) || string.IsNullOrWhiteSpace(change.After)
                || string.IsNullOrWhiteSpace(change.Summary)) return details;
            change = change with
            {
                Title = Limit(change.Title, 200), Summary = Limit(change.Summary, 1000),
                Before = change.Before == null ? null : Limit(change.Before, ChangeTextLimit),
                After = Limit(change.After, ChangeTextLimit), Path = change.Path == null ? null : Limit(change.Path, 2048)
            };
            return details with { Changes = (Changes ?? []).Append(change).TakeLast(ChangeLimit).ToArray() };
        }
        catch (JsonException) { return details; }
    }

    private static string ToolLabel(string tool) => tool switch
    {
        "web_search" => "联网搜索", "deepseek_search" => "DeepSeek 搜索",
        "web_fetch" => "读取网页", "deepseek_fetch" => "DeepSeek 读取网页",
        "read_attachment" => "读取附件", "search_attachment" => "检索附件",
        AssistantScreenshotTool.Name => "截取屏幕",
        AssistantScheduleTools.GetDay => "查询课表",
        AssistantScheduleTools.GetCurrent => "查询当前课程",
        AssistantScheduleTools.GetNext => "查询下一节课",
        AssistantWorkspaceService.SearchTool => "搜索工作区",
        AssistantWorkspaceService.ReadTool => "读取工作区文件",
        AssistantWorkspaceService.OfficeReadTool => "读取 Office 文件",
        AssistantWorkspaceService.OfficeEditTool => "修改 Office 文件",
        AssistantWorkspaceService.OfficeCreatePresentationTool => "生成 PowerPoint",
        AssistantWorkspaceService.CreateTool or AssistantWorkspaceService.EditTool => "准备文件草稿",
        AssistantWorkspaceService.BatchTool => "审核项目文件改动",
        AssistantWorkspaceService.VerifyTool => "验证 .NET 项目",
        AssistantPluginLookup.Name => "查询 ClassIsland 插件",
        AssistantAiIslandSettingsTool.Name => "读取或修改 AIIsland 设置",
        AssistantPluginRosterTool.Name => "读取或修改插件名单",
        AssistantInstalledPluginConfigTool.Name => "定位或修改插件配置",
        AssistantWorkspaceService.PluginConfigEditTool => "修改插件配置",
        AssistantWorkspaceService.PluginConfigOpenTool => "打开插件配置目录",
        AssistantCommandTool.ToolName => "运行命令",
        AssistantClassIslandTools.SetDayPlanTool => "调整课表",
        AssistantClassIslandTools.DutyTool => "查询值日",
        AssistantClassIslandTools.ReminderCreateTool => "新建提醒",
        AssistantClassIslandTools.ReminderListTool => "查看提醒",
        AssistantClassIslandTools.ExamModeTool => "设置考试模式",
        AssistantClassIslandTools.ConfigTool => "查看配置",
        AssistantClassIslandTools.AutomationListTool => "查看自动化",
        AssistantClassIslandTools.AutomationToggleTool => "调整自动化",
        AssistantClassIslandTools.WorkflowTool => "保存自动化规则",
        AssistantClassIslandTools.SettingsTool => "ClassIsland 设置",
        AssistantClassIslandTools.ScheduleImportTool => "录入课表草稿",
        AssistantClassIslandTools.ScheduleRecurringTool => "保存长期课表",
        AssistantClassIslandTools.DutyWriteTool => "修改值日名单",
        _ => "工具调用"
    };
    private static string ResultText(AssistantAgentEvent update) => update.Tool switch
    {
        AssistantScheduleTools.GetDay or AssistantScheduleTools.GetCurrent or AssistantScheduleTools.GetNext
            => AssistantScheduleTools.DescribeResult(update.Text),
        AssistantWorkspaceService.SearchTool or AssistantWorkspaceService.ReadTool or AssistantWorkspaceService.CreateTool
            or AssistantWorkspaceService.EditTool or AssistantWorkspaceService.OfficeReadTool or AssistantWorkspaceService.OfficeEditTool
            or AssistantWorkspaceService.OfficeCreatePresentationTool or AssistantWorkspaceService.BatchTool or AssistantWorkspaceService.VerifyTool
            => AssistantWorkspaceService.Describe(update.Tool, update.Text),
        AssistantClassIslandTools.SetDayPlanTool or AssistantClassIslandTools.DutyTool
            or AssistantClassIslandTools.ReminderCreateTool or AssistantClassIslandTools.ReminderListTool
            or AssistantClassIslandTools.ExamModeTool or AssistantClassIslandTools.ConfigTool
            or AssistantClassIslandTools.AutomationListTool or AssistantClassIslandTools.AutomationToggleTool
            => AssistantClassIslandTools.DescribeResult(update.Tool, update.Text),
        AssistantAiIslandSettingsTool.Name or AssistantPluginRosterTool.Name or AssistantInstalledPluginConfigTool.Name or AssistantWorkspaceService.PluginConfigEditTool
            or AssistantWorkspaceService.PluginConfigOpenTool
            => AssistantClassIslandTools.DescribeResult(update.Tool, update.Text),
        _ when AssistantClassIslandTools.IsEditingTool(update.Tool)
            => AssistantClassIslandTools.DescribeResult(update.Tool, update.Text),
        _ => update.Text
    };
    private static string Separator(string text) => text.Length == 0 ? "" : "\n\n";
    private static string Append(string previous, string next, int limit)
        => previous.Length >= limit ? previous : Limit(previous + next, limit);
    private static string Limit(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var length = limit - Truncated.Length;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + Truncated;
    }
}
