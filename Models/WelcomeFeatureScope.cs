namespace ClassIsland.AISmartClass.Models;

/// <summary>
/// 欢迎向导的功能范围：「仅 Agent」只保留岛上助手，关闭全部自动提醒时机；
/// 「全量功能」沿用用户原有勾选。放在这里便于单独验证。
/// </summary>
internal static class WelcomeFeatureScope
{
    internal const string AgentOnly = "agent";
    internal const string Full = "full";

    internal static bool IsAgentOnly(string? scope) =>
        string.Equals(scope, AgentOnly, StringComparison.OrdinalIgnoreCase);

    /// <summary>仅 Agent 时强制关闭贴心提醒总开关和所有自动提醒时机；全量不做改动。</summary>
    internal static void Apply(SmartClassNotifierSettings settings, string? scope)
    {
        if (!IsAgentOnly(scope)) return;
        settings.EnableThoughtfulReminder = false;
        settings.EnableBeforeSchoolReminder = false;
        settings.EnableBeforeClassReminder = false;
        settings.EnableAfterSchoolSummary = false;
        settings.EnableClassChangeAlert = false;
        settings.EnableMusicIsland = false;
    }
}
