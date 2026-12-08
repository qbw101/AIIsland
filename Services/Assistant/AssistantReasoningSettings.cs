using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.AISmartClass.Models;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Agent-only reasoning preference. Never reads or writes AISettings.</summary>
internal sealed record AssistantReasoningSettings
{
    // Preserve the assistant's previous non-thinking default until the user chooses a level.
    public int Level { get; init; }
    [JsonIgnore] public bool Enabled => Level > 0;
    [JsonIgnore] public ThinkingEffort Effort => Level switch
    {
        2 => ThinkingEffort.Low, 3 => ThinkingEffort.Medium, 4 => ThinkingEffort.High, _ => ThinkingEffort.Auto
    };
    internal static readonly string[] Labels = ["关闭", "自动", "低", "中", "高"];
    public static event Action? Changed;

    public static AssistantReasoningSettings Load(string? directory = null)
    {
        try
        {
            var path = GetPath(directory);
            var settings = File.Exists(path) ? JsonSerializer.Deserialize<AssistantReasoningSettings>(File.ReadAllText(path)) : null;
            return settings is { Level: >= 0 and <= 4 } ? settings : new();
        }
        catch { return new(); }
    }

    public static void Save(int level, string? directory = null)
    {
        if (level is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(level));
        var path = GetPath(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new AssistantReasoningSettings { Level = level }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        if (directory == null)
            foreach (var subscriber in Changed?.GetInvocationList() ?? [])
                try { ((Action)subscriber)(); } catch { }
    }

    private static string GetPath(string? directory) => Path.Combine(directory ?? Plugin.ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "assistant-reasoning.json");
}
