using System.Text.Json;
using System.Text.Json.Nodes;
using ClassIsland.AISmartClass.Models;
using ClassIsland.Core;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Compatibility writer for the host's Settings.json when its save service is absent.</summary>
internal sealed class ClassIslandSettingsFile(string path)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static ClassIslandSettingsFile ForHost() =>
        new(Path.Combine(CommonDirectories.AppRootFolderPath, "Settings.json"));

    private byte[] ReadBytes()
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("找不到可用的 ClassIsland 本地设置文件。");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("ClassIsland 配置文件路径指向链接。");
        return File.ReadAllBytes(path);
    }

    private static JsonObject Parse(byte[] bytes)
    {
        var json = bytes.AsSpan();
        if (json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) json = json[3..];
        return JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidOperationException("ClassIsland 本地设置格式不兼容。");
    }

    internal JsonObject Read() => Parse(ReadBytes());

    internal JsonObject? TryRead()
    {
        try { return Read(); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool? ReadBoolean(JsonObject root, string name)
        => ReadValue(root, name, typeof(bool)) as bool?;

    internal static object? ReadValue(JsonObject root, string name, Type type)
    {
        if (Find(root, name) is not JsonValue value) return null;
        if (type == typeof(bool) && value.TryGetValue<bool>(out var enabled)) return enabled;
        if (type == typeof(int) && value.TryGetValue<int>(out var integer)) return integer;
        if (type == typeof(double) && value.TryGetValue<double>(out var number)) return number;
        return null;
    }

    internal static bool IsOverlaid(JsonObject root, string name)
    {
        return new[] { "SettingsOverlay", "SettingsOverlays" }.Any(key =>
            Find(root, key) is JsonObject overlays && overlays.Any(entry =>
                string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase)));
    }

    internal static JsonNode? Find(JsonObject root, string name)
        => root.FirstOrDefault(item => string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    internal void SetBoolean(string name, bool expected, bool enabled) => SetValue(name, expected, enabled);

    internal void SetValue(string name, object expected, object value)
    {
        var type = expected.GetType();
        Update(root =>
        {
            if (IsOverlaid(root, name)) throw new InvalidOperationException("此设置受自动化叠层控制。");
            if (!Equals(ReadValue(root, name, type), expected))
                throw new InvalidOperationException("本地设置已变化或格式不兼容，请重新查看。");
            var actualName = root.Select(item => item.Key)
                .FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ?? name;
            root[actualName] = JsonSerializer.SerializeToNode(value, type);
        }, root => Equals(ReadValue(root, name, type), value));
    }

    internal bool ContainsReminder(Guid provider, Guid id) => ContainsReminder(Read(), provider, id);

    internal void AppendReminder(Guid provider, CustomReminder reminder) => Update(root =>
    {
        var settings = ProviderSettings(root, provider)
            ?? throw new InvalidOperationException("本地配置未包含 AIIsland 通知设置。");
        if (Find(settings, "customReminders") is not { } node)
            settings["customReminders"] = node = new JsonArray();
        if (node is not JsonArray reminders) throw new InvalidOperationException("本地提醒列表格式不兼容。");
        if (!ContainsReminder(root, provider, reminder.Id))
            reminders.Add(JsonSerializer.SerializeToNode(reminder));
    }, root => ContainsReminder(root, provider, reminder.Id));

    private static JsonObject? ProviderSettings(JsonObject root, Guid provider)
    {
        if (Find(root, "NotificationProvidersSettings") is not JsonObject providers) return null;
        return providers.FirstOrDefault(entry =>
            Guid.TryParse(entry.Key, out var id) && id == provider).Value as JsonObject;
    }

    private static bool ContainsReminder(JsonObject root, Guid provider, Guid id) =>
        ProviderSettings(root, provider) is { } settings && Find(settings, "customReminders") is JsonArray reminders
        && reminders.OfType<JsonObject>().Any(item =>
            Find(item, "id") is JsonValue value && value.TryGetValue<string>(out var text)
            && Guid.TryParse(text, out var saved) && saved == id);

    internal void Update(Action<JsonObject> edit, Func<JsonObject, bool> verify)
    {
        var original = ReadBytes();
        var root = Parse(original);
        edit(root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, root, Json);
                file.Flush(flushToDisk: true);
            }
            if (!ReadBytes().AsSpan().SequenceEqual(original))
                throw new InvalidOperationException("ClassIsland 在保存前更新了设置，请重新查看。");
            File.Replace(temp, path, path + ".aiisland.bak");
            if (!verify(Read())) throw new IOException("本地设置写入后核验失败。");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
