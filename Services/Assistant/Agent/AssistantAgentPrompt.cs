using System.Globalization;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

/// <summary>Versioned product prompt; runtime capabilities are supplied separately by trusted code.</summary>
public static class AssistantAgentPrompt
{
    public const string Version = "aiisland-agent-v19";
    public static string Text { get; } = Load();
    private static string Load()
    {
        using var source = typeof(AssistantAgentPrompt).Assembly.GetManifestResourceStream(
            "ClassIsland.AISmartClass.Data.AssistantAgentPrompt.md")
            ?? throw new InvalidOperationException("未找到助手提示词资源。");
        using var reader = new StreamReader(source);
        return reader.ReadToEnd();
    }
    public static string Build(IEnumerable<AssistantToolDefinition> tools, DateTime businessNow)
        => Text + "\n\n提示词版本：" + Version + "\n当前业务时间：" + businessNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
           + "\n本次可调用工具（由程序提供）：" + string.Join("、", tools.Select(t => t.Name).DefaultIfEmpty("无"))
           + "\n未列出的能力不可调用。";
}
