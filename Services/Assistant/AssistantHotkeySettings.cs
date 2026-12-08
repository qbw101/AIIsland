using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal enum AssistantShortcut { Open = 1, Talk, Cancel, Confirm, Regenerate, FileDrop, Reject, Screenshot }

[Flags]
internal enum HotkeyModifiers : uint { Alt = 1, Ctrl = 2, Shift = 4, Win = 8 }

internal readonly record struct AssistantHotkeyBinding(AssistantShortcut Shortcut, int Key,
    HotkeyModifiers Modifiers = HotkeyModifiers.Ctrl | HotkeyModifiers.Alt)
{
    [JsonIgnore]
    public string Label => $"{AssistantHotkeySettings.ModifierLabel(Modifiers)}+{AssistantHotkeySettings.KeyLabel(Key)}";
}

internal static class AssistantHotkeySettings
{
    internal static IReadOnlyList<AssistantHotkeyBinding> Defaults { get; } = Array.AsReadOnly(new AssistantHotkeyBinding[]
    {
        new(AssistantShortcut.Open, 'A'), new(AssistantShortcut.Talk, 0x20),
        new(AssistantShortcut.Confirm, 0x0D), new(AssistantShortcut.Reject, 'C'),
        new(AssistantShortcut.Regenerate, 'R'), new(AssistantShortcut.Screenshot, 'S'),
        new(AssistantShortcut.FileDrop, 'U'), new(AssistantShortcut.Cancel, 0x08)
    });

    private static readonly (HotkeyModifiers Modifier, string Label)[] ModifierNames =
        [(HotkeyModifiers.Ctrl, "Ctrl"), (HotkeyModifiers.Alt, "Alt"), (HotkeyModifiers.Shift, "Shift"), (HotkeyModifiers.Win, "Win")];
    internal static IReadOnlyList<HotkeyModifiers> ModifierOptions { get; } = Enumerable.Range(1, 15)
        .Select(flags => (HotkeyModifiers)flags).Where(ValidModifiers).ToArray();
    private static readonly Dictionary<int, string> NamedKeys = new()
    {
        [0x20] = "Space", [0x0D] = "Enter", [0x08] = "Backspace", [0x1B] = "Esc", [0x09] = "Tab",
        [0x2E] = "Delete", [0x2D] = "Insert", [0x24] = "Home", [0x23] = "End", [0x21] = "Page Up", [0x22] = "Page Down",
        [0x25] = "←", [0x26] = "↑", [0x27] = "→", [0x28] = "↓"
    };
    internal static IReadOnlyList<int> KeyOptions { get; } = Enumerable.Range('A', 26).Concat(Enumerable.Range('0', 10))
        .Concat(Enumerable.Range(0x70, 24).Where(key => key != 0x7B)).Concat(NamedKeys.Keys).ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    internal static string ModifierLabel(HotkeyModifiers modifiers) => string.Join('+', ModifierNames
        .Where(item => (modifiers & item.Modifier) != 0).Select(item => item.Label));

    internal static string KeyLabel(int key) => key is >= 0x70 and <= 0x87 ? $"F{key - 0x6F}"
        : NamedKeys.TryGetValue(key, out var name) ? name : ((char)key).ToString();

    internal static string ActionLabel(AssistantShortcut shortcut) => shortcut switch
    {
        AssistantShortcut.Open => "打开助手 / 查看全文",
        AssistantShortcut.Talk => "按住说话，松开识别",
        AssistantShortcut.Confirm => "确认转写或允许操作",
        AssistantShortcut.Reject => "拒绝转写或待确认操作",
        AssistantShortcut.Regenerate => "重新生成上一回答",
        AssistantShortcut.Screenshot => "截图提问",
        AssistantShortcut.FileDrop => "打开文件投递窗",
        AssistantShortcut.Cancel => "取消当前任务",
        _ => throw new ArgumentOutOfRangeException(nameof(shortcut))
    };

    internal static IReadOnlyList<AssistantHotkeyBinding> Validate(IReadOnlyList<AssistantHotkeyBinding> bindings)
    {
        if (bindings.Count != Defaults.Count || bindings.Select(item => item.Shortcut).Distinct().Count() != Defaults.Count ||
            bindings.Any(item => !Enum.IsDefined(item.Shortcut) || !ValidModifiers(item.Modifiers) || !KeyOptions.Contains(item.Key)))
            throw new InvalidOperationException("请为每项操作选择有效的修饰键和按键。");
        var duplicate = bindings.GroupBy(item => (item.Key, item.Modifiers)).FirstOrDefault(group => group.Count() > 1);
        if (duplicate != null)
            throw new InvalidOperationException($"{duplicate.First().Label} 已同时分配给 {string.Join("、", duplicate.Select(item => ActionLabel(item.Shortcut)))}。");
        return Array.AsReadOnly(Defaults.Select(item => bindings.Single(binding => binding.Shortcut == item.Shortcut)).ToArray());
    }

    private static bool ValidModifiers(HotkeyModifiers flags) => ((uint)flags & ~15u) == 0 &&
        (flags & (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Win)) != 0;

    internal static IReadOnlyList<AssistantHotkeyBinding> Load(string directory)
    {
        try
        {
            var file = Path.Combine(directory, "assistant-shortcuts.json");
            var settings = JsonSerializer.Deserialize<AssistantHotkeyBinding[]>(File.ReadAllText(file), Json);
            return Validate(settings ?? []);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Defaults; }
    }

    internal static void Save(string directory, IReadOnlyList<AssistantHotkeyBinding> bindings)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "assistant-shortcuts.json");
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(bindings, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
