using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Pinned sherpa-onnx CLI, isolated from the host's native libraries.</summary>
public sealed class AutomaticSenseVoiceTranscriber(Func<string> cacheDirectory) : IAssistantTranscriber
{
    internal const string Build = "sherpa-onnx-v1.12.14-win-x64-shared";
    internal const string Repository = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17";
    internal const string Revision = "2365baeacb507f821a0c8120fcee3d484dba7a07";
    internal static readonly SpeechAsset Runtime = new(Build + ".tar.bz2", RuntimeUrl,
        26582353, "78fa331bac4d20828a867b14283950727ce668fe751d1a792352b7e035b0ffe1",
        SpeechMirrors.GitHub(RuntimeUrl));
    internal static readonly SpeechAsset Model = Asset("model.int8.onnx", 239233841,
        "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51");
    internal static readonly SpeechAsset Tokens = Asset("tokens.txt", 315894,
        "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc");
    private readonly WhisperSpeechAssets _downloads = new(cacheDirectory);
    private string? _executable;
    private static string RuntimeUrl => $"https://github.com/k2-fsa/sherpa-onnx/releases/download/v1.12.14/{Build}.tar.bz2";
    private static SpeechAsset Asset(string name, long size, string hash) => new(name,
        $"https://huggingface.co/{Repository}/resolve/{Revision}/{name}", size, hash,
        SpeechMirrors.HuggingFace(Repository, Revision, name));
    private static string TarExecutable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");

    public void ValidateConfiguration()
    {
        if (!AssistantSpeechModels.SupportsSenseVoice)
            throw new InvalidOperationException("SenseVoice 自动安装目前支持 Windows x64，请切换 Whisper。");
        if (!File.Exists(TarExecutable))
            throw new InvalidOperationException("系统缺少 Windows tar 解压组件，请更新 Windows 或切换 Whisper。");
        _ = cacheDirectory();
    }

    public async Task PrepareAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        ValidateConfiguration();
        var root = Path.GetFullPath(cacheDirectory());
        Directory.CreateDirectory(root);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            foreach (var (asset, label) in new[] { (Runtime, "SenseVoice 识别组件"), (Model, "SenseVoice 中文模型"), (Tokens, "SenseVoice 词表") })
                await _downloads.EnsureDownloadAsync(asset, Path.Combine(root, asset.Name), label, progress, timeout.Token).ConfigureAwait(false);
            progress(new("正在安装并校验 SenseVoice 识别组件…"));
            var runtime = Path.Combine(root, Build);
            Directory.CreateDirectory(runtime);
            foreach (var (name, size, hash) in new[]
            {
                ("sherpa-onnx-offline.exe", 2035712L, "18b9092ce44db439c66270b25005b2949b8a4d2502ed5cc17036a828fbae9c37"),
                ("onnxruntime.dll", 10951200L, "b9dba35ec85d49c0186332c19a01601ae598ede701b79dcc70de50d4dba36fa6"),
                ("onnxruntime_providers_shared.dll", 22560L, "ba645bf03bd60df622cf27d6111d1359506a90d0e3b5558f0a271f0b560cf97c")
            })
            {
                if (await WhisperSpeechAssets.MatchesAsync(Path.Combine(runtime, name), size, hash, timeout.Token).ConfigureAwait(false)) continue;
                await ExtractFileAsync(Path.Combine(root, Runtime.Name), runtime, name, timeout.Token).ConfigureAwait(false);
                if (!await WhisperSpeechAssets.MatchesAsync(Path.Combine(runtime, name), size, hash, timeout.Token).ConfigureAwait(false))
                    throw new InvalidOperationException("SenseVoice 运行文件校验失败，请重新准备。");
            }
            _executable = Path.Combine(runtime, "sherpa-onnx-offline.exe");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("SenseVoice 资源准备超时，请检查网络后重试。"); }
    }

    private static async Task ExtractFileAsync(string archive, string directory, string name, CancellationToken ct)
    {
        // Extract one known member to stdout, never let tar write arbitrary archive paths.
        var target = Path.Combine(directory, name);
        var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        var info = StartInfo(TarExecutable, Path.GetDirectoryName(archive)!);
        foreach (var arg in new[] { "-xOf", Path.GetFileName(archive), Build + "/bin/" + name }) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("无法启动系统解压组件。");
            using var cancellation = ct.Register(() => Kill(process));
            var diagnostic = ReadBoundedAsync(process.StandardError);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await process.StandardOutput.BaseStream.CopyToAsync(output, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await diagnostic.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || new FileInfo(partial).Length == 0)
                throw new InvalidOperationException("SenseVoice 运行文件解压失败，请重试。");
            File.Move(partial, target, true);
        }
        finally
        {
            Kill(process);
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    public async Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken ct)
    {
        if (_executable == null) throw new InvalidOperationException("SenseVoice 尚未准备完成。");
        var root = Path.GetFullPath(cacheDirectory());
        var name = "input-" + Guid.NewGuid().ToString("N") + ".wav";
        var wave = Path.Combine(root, name);
        try
        {
            await File.WriteAllBytesAsync(wave, audio.Wave, ct).ConfigureAwait(false);
            using var process = new Process { StartInfo = CreateStartInfo(_executable, root, name) };
            ct.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("无法启动 SenseVoice。");
            var stdout = ReadBoundedAsync(process.StandardOutput);
            var stderr = ReadBoundedAsync(process.StandardError);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                Kill(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("SenseVoice 识别超过 3 分钟，请缩短录音重试。");
            }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("SenseVoice 识别失败，请重新安装模型或切换 Whisper。");
            return ParseResult(await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false));
        }
        finally { if (File.Exists(wave)) File.Delete(wave); }
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string directory, string wave)
    {
        var info = StartInfo(executable, directory);
        foreach (var arg in new[] { "--sense-voice-model=model.int8.onnx", "--tokens=tokens.txt",
            "--sense-voice-language=zh", "--sense-voice-use-itn=true", "--num-threads=4", wave })
            info.ArgumentList.Add(arg);
        return info;
    }

    private static ProcessStartInfo StartInfo(string executable, string directory) => new(executable)
    {
        WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
    };

    internal static string ParseResult(string output)
    {
        foreach (var line in output.Split('\n').Reverse())
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    return Regex.Replace(text.GetString() ?? "", @"<\|[^<>\r\n]*\|>", "").Trim();
            }
            catch (JsonException) { }
        }
        throw new InvalidOperationException("SenseVoice 未返回可用的文字，请重录。");
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            if (text.Length < 2_000_000) text.Append(buffer, 0, Math.Min(count, 2_000_000 - text.Length));
        return text.ToString();
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }
}
