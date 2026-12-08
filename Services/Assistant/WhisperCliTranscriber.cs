using System.Diagnostics;
using System.IO;
using System.Text;

namespace ClassIsland.AISmartClass.Services.Assistant;

public sealed record AssistantSpeechOptions
{
    public string ExecutablePath { get; init; } = "";
    public string ModelPath { get; init; } = "";

    public void Validate()
    {
        if (!Path.IsPathFullyQualified(ExecutablePath) || !File.Exists(ExecutablePath))
            throw new InvalidOperationException("语音识别组件尚未准备完成，请重新录音以自动准备。");
        if (!Path.IsPathFullyQualified(ModelPath) || !File.Exists(ModelPath))
            throw new InvalidOperationException("语音识别模型尚未准备完成，请重新录音以自动准备。");
        if (Path.GetFileName(ModelPath).Contains(".en.", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("中文识别请选择多语言模型，不要使用 .en 英语专用模型。");
    }
}

/// <summary>Local whisper.cpp worker. Resource preparation is handled by the automatic transcriber.</summary>
public sealed class WhisperCliTranscriber(Func<AssistantSpeechOptions> optionsFactory) : IAssistantTranscriber
{
    public void ValidateConfiguration() => optionsFactory().Validate();

    public async Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken ct)
    {
        var options = optionsFactory();
        options.Validate();
        // Windows upstream CLI cannot reliably open UTF-8 absolute paths. Its working directory
        // is passed through the wide Win32 API; keep all CLI file arguments relative and ASCII.
        var directory = Path.Combine(Path.GetDirectoryName(options.ModelPath)!, "AIIsland-Speech-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var wave = Path.Combine(directory, "input.wav");
            var output = Path.Combine(directory, "transcript");
            await File.WriteAllBytesAsync(wave, audio.Wave, ct).ConfigureAwait(false);
            using var process = new Process { StartInfo = CreateJobStartInfo(options, wave, output) };
            ct.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("无法启动 whisper-cli。");
            // Drain both pipes concurrently without logging transcripts or accumulating diagnostic output.
            var stdout = DrainAsync(process.StandardOutput);
            var stderr = DrainAsync(process.StandardError);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("语音识别超过 3 分钟，请使用更小的模型或更短的录音。");
            }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("语音识别程序失败，请检查模型、原生库和处理器兼容性。");
            var file = output + ".txt";
            if (!File.Exists(file)) throw new InvalidOperationException("语音识别程序没有生成文字结果。");
            return (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Trim();
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { Logger.Info("语音临时文件清理失败，请检查临时目录。"); }
            catch (UnauthorizedAccessException) { Logger.Info("语音临时目录无删除权限。"); }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(AssistantSpeechOptions options, string wave, string output)
    {
        var info = new ProcessStartInfo(options.ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-m", options.ModelPath, "-f", wave, "-l", "zh", "-otxt", "-of", output, "-nt" })
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static ProcessStartInfo CreateJobStartInfo(AssistantSpeechOptions options, string wave, string output)
    {
        var directory = Path.GetDirectoryName(options.ModelPath)!;
        var info = CreateStartInfo(options with { ModelPath = Path.GetFileName(options.ModelPath) },
            Path.GetRelativePath(directory, wave), Path.GetRelativePath(directory, output));
        info.WorkingDirectory = directory;
        return info;
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
    }
}
