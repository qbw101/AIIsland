using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Installs pinned official CPU binaries and a multilingual model on first use.</summary>
public sealed class AutomaticWhisperTranscriber(Func<string> cacheDirectory) : IAssistantTranscriber
{
    private readonly WhisperSpeechAssets _assets = new(cacheDirectory);
    private AssistantSpeechOptions? _prepared;

    public void ValidateConfiguration()
    {
        _ = WhisperSpeechAssets.RuntimeAsset();
        _ = cacheDirectory();
    }

    public async Task PrepareAsync(Action<SpeechPreparation> progress, CancellationToken ct)
        => _prepared = await _assets.EnsureAsync(progress, ct).ConfigureAwait(false);

    public async Task<string> TranscribeAsync(RecordedAudio audio, CancellationToken ct)
    {
        var options = _prepared ?? await _assets.EnsureAsync(_ => { }, ct).ConfigureAwait(false);
        return await new WhisperCliTranscriber(() => options).TranscribeAsync(audio, ct).ConfigureAwait(false);
    }
}

internal sealed class WhisperSpeechAssets(Func<string> cacheDirectory, HttpClient? client = null, SpeechSourceSelector? selector = null)
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private const string ModelRevision = "5359861c739e955e79d9a303bcbc70fb988958b1";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = client ?? SharedHttp;
    private readonly SpeechSourceSelector _sources = selector ?? new SpeechSourceSelector(client ?? SharedHttp);
    internal const string Build = "b5454";
    // Small Q8 prioritizes Mandarin recognition over tiny's download size. A separate filename
    // automatically migrates existing installations without silently reusing the tiny cache.
    internal static readonly SpeechAsset Model = new("ggml-small-q8_0.bin",
        $"https://huggingface.co/ggerganov/whisper.cpp/resolve/{ModelRevision}/ggml-small-q8_0.bin",
        264464607, "49c8fb02b65e6049d5fa6c04f81f53b867b5ec9540406812c643f177317f779f",
        SpeechMirrors.HuggingFace("ggerganov/whisper.cpp", ModelRevision, "ggml-small-q8_0.bin"));

    internal static SpeechAsset RuntimeAsset()
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("此版本的自动语音识别暂仅支持 Windows。");
        var (name, size, hash) = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => ("whisper-bin-x64.zip", 8928640L, "6ba69e3482d7826214f90a6a9c84ca07782aec1e1d0c6a7c30c994fd5d816ccb"),
            Architecture.X86 => ("whisper-bin-Win32.zip", 5523979L, "b6cb078ee5d4df0f9dcdb4f820210c59bd6534c84fdb13c35bc8a51d1233451f"),
            Architecture.Arm64 => ("whisper-bin-win-cpu-arm64.zip", 4371193L, "28c37e7b598c3d9bbfef94f3bd67f2ee6f12b7c86f3da5edcf5e4308d615ff6d"),
            _ => throw new InvalidOperationException("当前处理器架构暂不支持自动语音识别。")
        };
        var url = $"https://github.com/ggml-org/whisper.cpp/releases/download/{Build}/{name}";
        return new(name, url, size, hash, SpeechMirrors.GitHub(url));
    }

    public async Task<AssistantSpeechOptions> EnsureAsync(Action<SpeechPreparation> progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = Path.GetFullPath(cacheDirectory());
            Directory.CreateDirectory(root);
            var runtime = RuntimeAsset();
            var archive = Path.Combine(root, Build + "-" + runtime.Name);
            var model = Path.Combine(root, Model.Name);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                await EnsureDownloadAsync(runtime, archive, "识别组件", progress, timeout.Token).ConfigureAwait(false);
                await EnsureDownloadAsync(Model, model, "中文识别模型 small Q8", progress, timeout.Token).ConfigureAwait(false);
                progress(new("正在校验并安装本地识别组件…"));
                var executable = await InstallRuntimeAsync(archive,
                    Path.Combine(root, Build + "-" + RuntimeInformation.ProcessArchitecture), timeout.Token).ConfigureAwait(false);
                return new() { ExecutablePath = executable, ModelPath = model };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new InvalidOperationException("语音资源下载超时，请检查网络后重新录音；无需填写路径。"); }
            catch (HttpRequestException)
            { throw new InvalidOperationException("语音资源暂时下载失败，请检查网络后重新录音；无需填写路径。"); }
        }
        finally { _gate.Release(); }
    }

    internal async Task EnsureDownloadAsync(SpeechAsset asset, string target, string label,
        Action<SpeechPreparation> progress, CancellationToken ct)
    {
        progress(new("正在检查本地" + label + "…"));
        if (await MatchesAsync(target, asset.Size, asset.Sha256, ct).ConfigureAwait(false)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sources = await _sources.OrderAsync(asset, label, progress, ct).ConfigureAwait(false);
        var plan = SpeechChunkedDownloader.Candidates(asset, sources);
        if (plan.Length >= 2)
        {
            var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                progress(new($"正在多源并发下载{label}…"));
                await SpeechChunkedDownloader.DownloadAsync(_http, asset, plan, partial, label, progress, ct).ConfigureAwait(false);
                if (await MatchesAsync(partial, asset.Size, asset.Sha256, ct).ConfigureAwait(false))
                {
                    File.Move(partial, target, overwrite: true);
                    return;
                }
                Logger.Info("语音资源分段下载校验失败，改用单来源下载");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { Logger.Info($"语音资源分段下载不可用: {ex.GetType().Name}，改用单来源下载"); }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
        for (var index = 0; index < sources.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            progress(new($"正在连接{label}下载源（{index + 1}/{sources.Length}）…"));
            try
            {
                var remaining = sources.Skip(index + 1).Select(source => source.BytesPerSecond).DefaultIfEmpty(0).Max();
                await DownloadFromAsync(asset, sources[index], remaining, target, label, progress,
                    index + 1 < sources.Length, ct).ConfigureAwait(false);
                return;
            }
            catch (SpeechSourceTooSlowException ex)
            { Logger.Info($"语音资源来源 {index + 1} 过慢（{ex.BytesPerSecond / 1024:F0} KB/s），切换下一个来源"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            { Logger.Info($"语音资源来源 {index + 1} 不可用: {ex.GetType().Name}"); }
        }
        throw new InvalidOperationException($"语音资源下载失败，已尝试 {sources.Length} 个来源，请检查网络后重新录音。");
    }

    private async Task DownloadFromAsync(SpeechAsset asset, SpeechSource source, double bestRemainingBytesPerSecond,
        string target, string label, Action<SpeechPreparation> progress, bool hasAlternatives, CancellationToken ct)
    {
        var partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        var watch = Stopwatch.StartNew();
        try
        {
            using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idleTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            var token = idleTimeout.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            request.Headers.UserAgent.ParseAdd("AIIsland-Speech/2.0");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            idleTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                throw new InvalidOperationException("语音资源大小不匹配，请稍后重试。");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long downloaded = 0;
            var nextReport = 0L;
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                int count;
                while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    idleTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    downloaded += count;
                    if (downloaded > asset.Size) throw new InvalidOperationException("语音资源大小超出预期，请稍后重试。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    var seconds = watch.Elapsed.TotalSeconds;
                    if (hasAlternatives && downloaded < asset.Size && seconds >= _sources.SlowSourceGrace.TotalSeconds
                        && _sources.PreferAnotherSource(downloaded / seconds, source.BytesPerSecond, bestRemainingBytesPerSecond))
                        throw new SpeechSourceTooSlowException(downloaded / seconds);
                    if (downloaded >= nextReport || downloaded == asset.Size)
                    {
                        nextReport = downloaded + 262144;
                        var speed = seconds < 1 ? "测量中" : $"{downloaded / seconds / 1048576d:F1} MB/s";
                        progress(new($"首次下载{label} {downloaded / 1048576d:F1}/{asset.Size / 1048576d:F1} MB（{downloaded * 100 / asset.Size}%，{speed}）",
                            downloaded / (double)asset.Size));
                    }
                }
            }
            if (downloaded != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("语音资源校验失败，未安装，请稍后重试。");
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: true);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    internal static async Task<bool> MatchesAsync(string path, long size, string hash, CancellationToken ct)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size) return false;
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<string> InstallRuntimeAsync(string archive, string directory, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        using var zip = ZipFile.OpenRead(archive);
        var selected = zip.Entries.Where(e => e.Name.Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase)
            || e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!selected.Any(e => e.Name.Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase))
            || selected.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new InvalidOperationException("语音识别组件不完整，无法安装。");
        foreach (var entry in selected)
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.GetFullPath(Path.Combine(root, entry.Name));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || entry.FullName.Replace('\\', '/').Split('/').Contains("..") || entry.Length > 100_000_000)
                throw new InvalidOperationException("语音组件文件格式异常，未安装。");
            await using var input = entry.Open();
            var expected = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
            if (await MatchesAsync(file, entry.Length, expected, ct).ConfigureAwait(false)) continue;
            var partial = file + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                await using (var source = entry.Open())
                await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await source.CopyToAsync(output, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(partial, file, overwrite: true);
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
        return Path.Combine(root, "whisper-cli.exe");
    }
}
