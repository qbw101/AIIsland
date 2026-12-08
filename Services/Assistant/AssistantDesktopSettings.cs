using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record AssistantDesktopSettings
{
    public bool Enabled { get; init; } = true;
    public int? X { get; init; }
    public int? Y { get; init; }

    private static string ConfigPath => Path.Combine(Plugin.ConfigFolderPath
        ?? throw new InvalidOperationException("插件配置目录尚未就绪。"), "assistant-desktop.json");

    internal static AssistantDesktopSettings Load()
    {
        try
        {
            return File.Exists(ConfigPath)
                ? JsonSerializer.Deserialize<AssistantDesktopSettings>(File.ReadAllText(ConfigPath)) ?? new()
                : new();
        }
        catch { return new(); }
    }

    internal void Save()
    {
        var path = ConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
