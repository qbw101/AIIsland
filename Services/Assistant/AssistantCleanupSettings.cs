using System.IO;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record AssistantCleanupSettings
{
    public bool Enabled { get; init; } = true;

    private static string ConfigPath => Path.Combine(Plugin.ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "assistant-text-cleanup.json");

    public static AssistantCleanupSettings Load()
    {
        try { return File.Exists(ConfigPath) ? JsonSerializer.Deserialize<AssistantCleanupSettings>(File.ReadAllText(ConfigPath)) ?? new() : new(); }
        catch { return new() { Enabled = false }; }
    }

    public static void Save(bool enabled)
    {
        var path = ConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new AssistantCleanupSettings { Enabled = enabled }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
