using System.IO;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// 上下文窗口与自动整理设置。窗口大小填 0 时按当前模型名推断，
/// 避免不同模型（32k / 128k / 200k）共用一个固定阈值。
/// </summary>
public sealed record AssistantContextSettings
{
    /// <summary>模型上下文窗口（token）。0 表示按模型名自动推断。</summary>
    public int ContextWindowTokens { get; init; }

    /// <summary>达到阈值时，在下一次提问前自动把较早对话整理成摘要。</summary>
    public bool AutoCompact { get; init; } = true;

    private static string ConfigPath => Path.Combine(Plugin.ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "assistant-context.json");

    public static AssistantContextSettings Load()
    {
        try
        {
            return File.Exists(ConfigPath)
                ? JsonSerializer.Deserialize<AssistantContextSettings>(File.ReadAllText(ConfigPath)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public static void Save(AssistantContextSettings settings)
    {
        var path = ConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
