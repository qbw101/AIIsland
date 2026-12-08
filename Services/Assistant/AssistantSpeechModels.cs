using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

public enum AssistantSpeechModel { SenseVoice, Whisper }

/// <summary>Only the assistant owns these model filenames. Call mutations through ManageSpeech.</summary>
public sealed class AssistantSpeechModels(Func<string> cacheDirectory) : IAssistantTranscriber
{
    private IAssistantTranscriber? _prepared;
    private AssistantSpeechModel? _selected;
    public static bool SupportsSenseVoice => OperatingSystem.IsWindows()
        && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    public AssistantSpeechModel Selected => _selected ??= LoadSelection();
    private string Root => Path.GetFullPath(cacheDirectory());
    private string SettingsFile => Path.Combine(Root, "model-selection.json");

    private AssistantSpeechModel LoadSelection()
    {
        try
        {
            if (File.Exists(SettingsFile)
                && Enum.TryParse<AssistantSpeechModel>(JsonSerializer.Deserialize<string>(File.ReadAllText(SettingsFile)), out var selected)
                && Enum.IsDefined(selected) && (selected != AssistantSpeechModel.SenseVoice || SupportsSenseVoice))
                return selected;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidOperationException) { }
        catch (JsonException) { }
        return SupportsSenseVoice ? AssistantSpeechModel.SenseVoice : AssistantSpeechModel.Whisper;
    }

    public void Select(AssistantSpeechModel model)
    {
        if (!Enum.IsDefined(model) || (model == AssistantSpeechModel.SenseVoice && !SupportsSenseVoice))
            throw new InvalidOperationException("SenseVoice 自动安装目前支持 Windows x64；此设备请使用 Whisper。");
        CheckDirectories();
        Directory.CreateDirectory(Root);
        var temporary = SettingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(model.ToString()));
            File.Move(temporary, SettingsFile, true);
            _selected = model;
            _prepared = null;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public string Status => ReadStatus().Text;

    internal (bool FilesPresent, string Text) ReadStatus()
    {
        try
        {
            var selected = Selected;
            var files = ModelFiles(selected);
            var ready = files.Take(selected == AssistantSpeechModel.SenseVoice ? 2 : 1).All(File.Exists);
            if (!ready) return (false, "模型未完整安装；下次说话时自动下载，无需填写路径。");
            var bytes = files.Where(File.Exists).Sum(p => new FileInfo(p).Length);
            return (true, $"模型已下载（{bytes / 1048576d:F1} MiB）；使用前会校验完整性。");
        }
        catch { return (false, "模型状态暂不可用，插件配置目录可能尚未就绪。"); }
    }

    public void UninstallSelected()
    {
        CheckDirectories();
        _prepared = null;
        // Deliberately keep the small shared runtime. No recursive deletion and no unknown filenames.
        foreach (var path in ModelFiles(Selected)) if (File.Exists(path)) File.Delete(path);
    }

    internal string[] ModelFiles(AssistantSpeechModel model) => model == AssistantSpeechModel.SenseVoice
        ? [Path.Combine(Root, "sensevoice", "model.int8.onnx"), Path.Combine(Root, "sensevoice", "tokens.txt")]
        : [Path.Combine(Root, WhisperSpeechAssets.Model.Name), Path.Combine(Root, "ggml-tiny.bin")];

    private void CheckDirectories()
    {
        foreach (var directory in new[] { Root, Path.Combine(Root, "sensevoice") })
            if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("语音目录是链接，无法自动管理模型，请改用普通插件目录。");
    }

    private IAssistantTranscriber Create() => Selected == AssistantSpeechModel.SenseVoice
        ? new AutomaticSenseVoiceTranscriber(() => Path.Combine(Root, "sensevoice"))
        : new AutomaticWhisperTranscriber(() => Root);
    public void ValidateConfiguration() { CheckDirectories(); Create().ValidateConfiguration(); }
    public async Task PrepareAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        var transcriber = Create();
        await transcriber.PrepareAsync(progress, ct).ConfigureAwait(false);
        _prepared = transcriber;
    }
    public Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken ct)
        => (_prepared ?? throw new InvalidOperationException("语音识别尚未准备完成。")).TranscribeAsync(audio, ct);
}
