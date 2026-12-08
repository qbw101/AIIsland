using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.AISmartClass.Views;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class AssistantAiIslandSettingsTool
{
    internal const string Name = "aiisland_settings";
    internal const string PluginId = "ClassIsland.AISmartClass";
    private const string GlobalFile = "aisettings.json";
    internal static event Action? AssistantPreferencesChanged;

    internal sealed record Setting(string Key, string Group, string Label, string File, string Format,
        Func<object?> Read, Func<string, object?> ReadSaved, Func<JsonElement, object?> Parse, Action<object?> Save,
        IReadOnlyList<string>? Choices, string Effect);

    private static readonly AssistantToolDefinition Definition = new(Name,
        "查询或修改 AIIsland 自己的运行时设置。省略 key 列出可用设置，group 可按 ai、web、appearance 或 assistant 筛选，指定 key 可读取一项。按返回的类型传 value 会显示确认卡片，保存后实时同步并回读。AIIsland 自己的设置直接使用此工具，无需打开插件配置目录。",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"group":{"type":"string","enum":["ai","web","appearance","assistant"]},"key":{"type":"string"},"value":{"type":["string","boolean","number","null"]}},"additionalProperties":false}
        """));

    private readonly Func<string> _configDirectory;
    private readonly IReadOnlyList<Setting> _settings;
    private readonly Func<AssistantApproval, CancellationToken, Task<bool>> _approve;
    private readonly Func<Action, CancellationToken, Task>? _dispatch;

    internal AssistantAiIslandSettingsTool(Func<string> configDirectory, IReadOnlyList<Setting> settings,
        Func<AssistantApproval, CancellationToken, Task<bool>> approve, Func<Action, CancellationToken, Task>? dispatch = null)
        => (_configDirectory, _settings, _approve, _dispatch) = (configDirectory, settings, approve, dispatch);

    internal AssistantToolRegistration Registration => new(Definition, ExecuteAsync);
    internal static bool IsAiIsland(string id) => string.Equals(id, PluginId, StringComparison.OrdinalIgnoreCase);

    internal static AssistantAiIslandSettingsTool CreateNative(Func<AssistantApproval, CancellationToken, Task<bool>> approve) => new(
        () => Plugin.ConfigFolderPath ?? throw new InvalidOperationException("AIIsland 配置目录尚未就绪。"),
        [.. GlobalSettings(() => Plugin.GetAISettings() ?? throw new InvalidOperationException("AIIsland 设置尚未就绪。"), SaveGlobal),
            .. AssistantPreferences()], approve,
        async (action, ct) => await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, ct));

    private async Task<string> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        try
        {
            using var json = JsonDocument.Parse(call.Arguments);
            var args = json.RootElement;
            var group = OptionalString(args, "group");
            var key = OptionalString(args, "key");
            var hasValue = args.TryGetProperty("value", out var requested);
            if (key == null)
            {
                if (hasValue) throw new InvalidOperationException("请先查询设置并提供要修改的 key。");
                var settings = await OnUiAsync(() => _settings.Where(item => group == null || item.Group == group)
                    .Select(item => Describe(item, item.Read())).ToArray(), ct).ConfigureAwait(false);
                return Wire(new { status = "ok", settings, message = $"找到 {settings.Length} 项 AIIsland 可用设置。" });
            }
            var selected = _settings.SingleOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("该设置未出现在可编辑列表中，请先查询设置项。");
            if (!hasValue)
            {
                var current = await OnUiAsync(selected.Read, ct).ConfigureAwait(false);
                return Wire(new { status = "ok", setting = Describe(selected, current), message = $"{selected.Label} · {Display(selected, current)}" });
            }

            var value = selected.Parse(requested);
            var preview = await OnUiAsync(() =>
            {
                ClassIslandHostSettings.EnsureEditable();
                var path = Path.Combine(_configDirectory(), selected.File);
                return (Current: selected.Read(), Path: path, Version: FileVersion(path));
            }, ct).ConfigureAwait(false);
            if (Equals(preview.Current, value))
                return Wire(new { status = "unchanged", message = "当前设置已是目标值。" });

            var title = $"AIIsland · {selected.Label}";
            var approved = await _approve(new AssistantApproval("plugin_settings", title, selected.Effect, preview.Path)
            { BeforeText = Display(selected, preview.Current), AfterText = Display(selected, value) }, ct).ConfigureAwait(false);
            if (!approved) return Wire(new { status = "rejected", message = "已取消修改 AIIsland 设置。" });

            var verified = await OnUiAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                ClassIslandHostSettings.EnsureEditable();
                var path = Path.Combine(_configDirectory(), selected.File);
                if (!string.Equals(preview.Path, path, StringComparison.OrdinalIgnoreCase) ||
                    !Equals(preview.Current, selected.Read()) || preview.Version != FileVersion(path))
                    throw new InvalidOperationException("设置在确认前已变化，请重新查看并预览。");
                selected.Save(value);
                var saved = selected.ReadSaved(path);
                if (!Equals(saved, value) || !Equals(selected.Read(), saved))
                    throw new IOException("AIIsland 设置保存后的运行值和文件回读不一致。");
                if (selected.Group == "assistant")
                    foreach (var listener in AssistantPreferencesChanged?.GetInvocationList() ?? [])
                        try { ((Action)listener)(); } catch (Exception ex) { Logger.Warn($"刷新助手设置页失败：{ex.GetType().Name}"); }
                return saved;
            }, ct).ConfigureAwait(false);
            return Wire(new { status = "ok", setting = Describe(selected, verified), message = "AIIsland 设置已保存并回读核验。",
                change = new AssistantClassIslandChange(title, selected.Effect, Display(selected, preview.Current), Display(selected, verified), preview.Path) });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Wire(new { status = "error", message = ex is InvalidOperationException ? ex.Message :
                ex is JsonException ? "无法解析设置参数或配置文件。" : "AIIsland 设置写入或回读失败，请在设置页核对。" });
        }
    }

    private async Task<T> OnUiAsync<T>(Func<T> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_dispatch == null) return action();
        T? result = default;
        await _dispatch(() => result = action(), ct).ConfigureAwait(false);
        return result!;
    }

    internal static IReadOnlyList<Setting> GlobalSettings(Func<AISettings> current, Action<AISettings> save)
    {
        Setting Global<T>(string key, string group, string label, string format, Func<AISettings, T> read,
            Action<AISettings, T> update, Func<JsonElement, T> parse, IReadOnlyList<string>? choices = null,
            string effect = "保存后同步到 AIIsland。当前对话的模型请求设置沿用本轮快照。") =>
            Bind(key, group, label, GlobalFile, format, () => read(current()), path => read(ReadFile<AISettings>(path)), value =>
            {
                // The settings window and runtime keep references to the active object. Stage a copy before publishing it.
                var next = JsonSerializer.Deserialize<AISettings>(JsonSerializer.SerializeToUtf8Bytes(current()))
                    ?? throw new InvalidOperationException("AIIsland 设置无法复制。");
                update(next, value);
                save(next);
            }, parse, choices, effect);

        Setting Toggle(string key, string group, string label, Func<AISettings, bool> read, Action<AISettings, bool> write,
            string effect = "保存后同步到 AIIsland。") => Global(key, group, label, "布尔值", read, write, Boolean, effect: effect);
        Setting Number(string key, string group, string label, int min, int max, Func<AISettings, int> read, Action<AISettings, int> write) =>
            Global(key, group, label, $"{min} 至 {max} 的整数", read, write, value => Integer(value, min, max));

        string[] tones = ["lively", "standard", "serious"];
        string[] efforts = ["auto", "low", "medium", "high"];
        string[] timeSources = ["system", "classisland"];
        var presets = PersonaCatalog.BuiltInPersonas.Select(item => item.Id).Prepend("").ToArray();
        return
        [
            Global("model", "ai", "模型名称", "当前接口提供的模型名称", s => s.Model, (s, v) => s.Model = v, ModelName),
            Global("tone_style", "ai", "语气风格", "从选项中选择", s => tones[Math.Clamp(s.ToneStyle, 0, tones.Length - 1)],
                (s, v) => s.ToneStyle = Array.IndexOf(tones, v), v => Choice(v, tones), tones),
            Global("temperature", "ai", "自定义温度", "0 至 2，null 或默认值 1 表示按语气决定", s => s.CustomTemperature,
                (s, v) => s.CustomTemperature = v, Temperature),
            Number("max_tokens", "ai", "回复输出上限", 0, 500, s => s.MaxTokens, (s, v) => s.MaxTokens = v),
            Number("timeout_seconds", "ai", "请求超时（秒）", 0, 30, s => s.TimeoutSeconds, (s, v) => s.TimeoutSeconds = v),
            Number("max_retries", "ai", "失败重试次数", 0, 5, s => s.MaxRetries, (s, v) => s.MaxRetries = v),
            Toggle("deep_thinking", "ai", "普通 AI 功能的深度思考", s => s.EnableDeepThinking, (s, v) => s.EnableDeepThinking = v),
            Global("thinking_effort", "ai", "普通 AI 功能的思考强度", "从选项中选择", s => s.ThinkingEffort.ToString().ToLowerInvariant(),
                (s, v) => s.ThinkingEffort = (ThinkingEffort)Array.IndexOf(efforts, v), v => Choice(v, efforts), efforts),
            Toggle("api_cache", "ai", "启用 AI 结果缓存", s => s.EnableApiCache, (s, v) => s.EnableApiCache = v),
            Number("cache_minutes", "ai", "缓存有效期（分钟）", 1, 60, s => s.CacheMinutes, (s, v) => s.CacheMinutes = v),
            Toggle("exam_serious_tone", "ai", "考试时使用严肃语气", s => s.UseSeriousToneInExamMode, (s, v) => s.UseSeriousToneInExamMode = v),
            Toggle("persona_enabled", "ai", "启用角色语气", s => s.PersonaEnabled, (s, v) => s.PersonaEnabled = v),
            Global("persona_preset", "ai", "角色预设", "预设 ID，空字符串表示使用已有的自定义角色", s => s.PersonaPresetId,
                (s, v) => s.PersonaPresetId = v, v => Choice(v, presets), presets),
            Toggle("web_search", "web", "允许联网搜索", s => s.EnableWebSearch, (s, v) => s.EnableWebSearch = v,
                "保存后同步到 AIIsland，岛上助手的联网工具在下一轮重新载入。"),
            Toggle("web_fetch", "web", "允许网页正文读取", s => s.EnableWebFetch, (s, v) => s.EnableWebFetch = v,
                "依赖联网搜索开启，岛上助手的联网工具在下一轮重新载入。"),
            Number("web_search_limit", "web", "搜索结果数量", 1, 10, s => s.WebSearchMaxResults, (s, v) => s.WebSearchMaxResults = v),
            Number("web_search_timeout", "web", "搜索超时（秒）", 3, 30, s => s.WebSearchTimeoutSeconds, (s, v) => s.WebSearchTimeoutSeconds = v),
            Global("time_source", "appearance", "业务时间来源", "system 或 classisland", s => s.TimeSource.Normalize() == BusinessTimeSource.SystemTime ? "system" : "classisland",
                (s, v) => s.TimeSource = v == "system" ? BusinessTimeSource.SystemTime : BusinessTimeSource.ClassIslandTime,
                v => Choice(v, timeSources), timeSources),
            Toggle("tray_break_reminder", "appearance", "托盘显示生成课间贴心提醒", s => s.TrayShowBeforeClassReminder, (s, v) => s.TrayShowBeforeClassReminder = v),
            Toggle("tray_daily_briefing", "appearance", "托盘显示生成智能每日简报", s => s.TrayShowBeforeSchoolReminder, (s, v) => s.TrayShowBeforeSchoolReminder = v),
            Toggle("tray_after_school_summary", "appearance", "托盘显示生成放学贴心总结", s => s.TrayShowAfterSchoolSummary, (s, v) => s.TrayShowAfterSchoolSummary = v),
            Toggle("tray_regenerate_homework", "appearance", "托盘显示重新生成作业量估算", s => s.TrayShowRegenerateHomework, (s, v) => s.TrayShowRegenerateHomework = v),
            Toggle("tray_exam_mode", "appearance", "托盘显示考试模式", s => s.TrayShowExamMode, (s, v) => s.TrayShowExamMode = v),
            Toggle("tray_regenerate_summary", "appearance", "托盘显示重新生成课表总结", s => s.TrayShowRegenerateSummary, (s, v) => s.TrayShowRegenerateSummary = v),
            Toggle("tray_regenerate_hint", "appearance", "托盘显示重新生成学习提示", s => s.TrayShowRegenerateHint, (s, v) => s.TrayShowRegenerateHint = v),
            Toggle("tray_reminders", "appearance", "托盘显示自定义提醒", s => s.TrayShowCustomReminders, (s, v) => s.TrayShowCustomReminders = v)
        ];
    }

    private static IEnumerable<Setting> AssistantPreferences()
    {
        string[] levels = ["off", "auto", "low", "medium", "high"];
        yield return Bind("assistant_reasoning", "assistant", "岛上助手思考强度", "assistant-reasoning.json", "从选项中选择",
            () => levels[AssistantReasoningSettings.Load().Level], path => levels[ReadFile<AssistantReasoningSettings>(path).Level],
            value => AssistantReasoningSettings.Save(Array.IndexOf(levels, value)), value => Choice(value, levels), levels, "下次对话使用新的思考强度。");
        yield return Bind("transcript_cleanup", "assistant", "AI 整理语音转写", "assistant-text-cleanup.json", "布尔值",
            () => AssistantCleanupSettings.Load().Enabled, path => ReadFile<AssistantCleanupSettings>(path).Enabled,
            AssistantCleanupSettings.Save, Boolean, null, "开启时会将转写文字发送给当前模型整理，下次录音使用新设置。");
        yield return Bind("context_auto_compact", "assistant", "自动整理上下文", "assistant-context.json", "布尔值",
            () => Plugin.AssistantContext.Settings.AutoCompact, path => ReadFile<AssistantContextSettings>(path).AutoCompact,
            enabled => SaveContext(Plugin.AssistantContext.Settings with { AutoCompact = enabled }), Boolean, null, "保存后会重新载入上下文设置。");
        yield return Bind("context_window_tokens", "assistant", "上下文窗口", "assistant-context.json", "0 至 2000000，0 表示按模型自动推断",
            () => Plugin.AssistantContext.Settings.ContextWindowTokens, path => ReadFile<AssistantContextSettings>(path).ContextWindowTokens,
            tokens => SaveContext(Plugin.AssistantContext.Settings with { ContextWindowTokens = tokens }),
            value => Integer(value, 0, 2_000_000), null, "保存后会重新载入上下文设置。");
        if (OperatingSystem.IsWindows())
            yield return Bind("desktop_button", "assistant", "桌面悬浮按钮", "assistant-desktop.json", "布尔值",
                () => AssistantDesktopSettings.Load().Enabled, path => ReadFile<AssistantDesktopSettings>(path).Enabled,
                SaveDesktop, Boolean, null, "保存后更新桌面悬浮按钮。");
    }

    private static Setting Bind<T>(string key, string group, string label, string file, string format,
        Func<T> read, Func<string, T> saved, Action<T> save, Func<JsonElement, T> parse, IReadOnlyList<string>? choices, string effect) =>
        new(key, group, label, file, format, () => read(), path => saved(path), value => parse(value), value => save((T)value!), choices, effect);

    private static T ReadFile<T>(string path) where T : class => JsonSerializer.Deserialize<T>(File.ReadAllText(path))
        ?? throw new InvalidOperationException("设置文件内容为空。");
    private static object Describe(Setting entry, object? value) => new
        { entry.Key, entry.Group, entry.Label, entry.Format, entry.Choices, value, display = Display(entry, value) };
    private static string Display(Setting entry, object? value) => (entry.Key, value) switch
    {
        (_, null) => "自动",
        (_, bool enabled) => enabled ? "开启" : "关闭",
        ("tone_style", "lively") => "活泼",
        ("tone_style", "standard") => "标准",
        ("tone_style", "serious") => "严肃",
        ("assistant_reasoning", "off") => "关闭",
        ("assistant_reasoning" or "thinking_effort", "auto") => "自动",
        ("assistant_reasoning" or "thinking_effort", "low") => "低",
        ("assistant_reasoning" or "thinking_effort", "medium") => "中",
        ("assistant_reasoning" or "thinking_effort", "high") => "高",
        ("time_source", "system") => "系统时间",
        ("time_source", "classisland") => "ClassIsland 时间",
        ("persona_preset", string preset) => PersonaCatalog.FindPreset(preset)?.Name ?? "自定义",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
    private static bool Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? value.GetBoolean() : throw new InvalidOperationException("该设置需要布尔值 true 或 false。");
    private static int Integer(JsonElement value, int min, int max) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) && number >= min && number <= max
        ? number : throw new InvalidOperationException($"该设置需要 {min} 至 {max} 的整数。");
    private static string Choice(JsonElement value, IReadOnlyList<string> options) => value.ValueKind == JsonValueKind.String &&
        options.Contains(value.GetString()!, StringComparer.Ordinal)
        ? value.GetString()! : throw new InvalidOperationException("该设置需要使用查询结果中列出的选项。");
    private static double? Temperature(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Number when value.TryGetDecimal(out var number) && number is >= 0 and <= 2 => Math.Abs(number - 1m) > 0.01m ? (double)number : null,
        _ => throw new InvalidOperationException("温度应在 0 至 2 之间，也可使用 null 恢复自动。")
    };
    private static string ModelName(JsonElement value) => value.ValueKind == JsonValueKind.String &&
        value.GetString()?.Trim() is { Length: > 0 and <= 200 } name && !name.Any(char.IsControl)
        ? name : throw new InvalidOperationException("请提供当前接口支持的有效模型名称。");
    private static string? OptionalString(JsonElement args, string name) => !args.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 and <= 100 } text ? text
        : throw new InvalidOperationException($"{name} 必须为非空文本。");
    private static string? FileVersion(string path)
    {
        try { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private static string Wire<T>(T result) => JsonSerializer.Serialize(result, AgentWireMessage.Json);

    private static void SaveGlobal(AISettings next)
    {
        var previous = Plugin.GetAISettings() ?? throw new InvalidOperationException("AIIsland 设置尚未就绪。");
        Plugin.SaveAISettingsFile(next);
        try { Plugin.SyncAISettings(next); }
        catch
        {
            Plugin.SaveAISettingsFile(previous);
            Plugin.SyncAISettings(previous);
            throw;
        }
    }

    private static void SaveContext(AssistantContextSettings settings)
    {
        AssistantContextSettings.Save(settings);
        Plugin.AssistantContext.Reload();
    }

    private static void SaveDesktop(bool enabled)
    {
        var previous = AssistantDesktopSettings.Load();
        (previous with { Enabled = enabled }).Save();
        try { AssistantDesktopButton.ApplyEnabled(enabled); }
        catch
        {
            previous.Save();
            AssistantDesktopButton.ApplyEnabled(previous.Enabled);
            throw;
        }
    }
}
