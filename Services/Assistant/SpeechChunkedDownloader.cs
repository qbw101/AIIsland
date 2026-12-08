using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>
/// Downloads one file as ranges spread over several mirrors at once. A single proxy connection is
/// throttled, so using a few of them raises aggregate throughput. A range that crawls is split in
/// half and handed back to the pool, so one dead mirror cannot stall the tail. The assembled file is
/// still verified by the usual size and SHA-256 check.
/// </summary>
internal static class SpeechChunkedDownloader
{
    private const int MaxConnections = 4;
    private const long ChunkSize = 2 * 1024 * 1024;
    private const long MinimumChunk = 512 * 1024;
    private const double MinimumBytesPerSecond = 120 * 1024;
    private static readonly TimeSpan SlowGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Large files use every mirror that answered the speed test, because a slow mirror only slows its own
    /// 2 MiB range and that range is split when it crawls. Mirrors that failed the test are left to the
    /// sequential fallback instead.
    /// </summary>
    public static SpeechSource[] Candidates(SpeechAsset asset, SpeechSource[] sources, long minimumSize = 8L * 1024 * 1024)
    {
        if (asset.Size < minimumSize) return [];
        var alive = sources.Where(source => source.BytesPerSecond > 0).ToArray();
        return alive.Length >= 2 ? alive : [];
    }

    public static async Task DownloadAsync(HttpClient http, SpeechAsset asset, SpeechSource[] sources, string partial,
        string label, Action<SpeechPreparation> progress, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<(long Start, long Length)>();
        for (long start = 0; start < asset.Size; start += ChunkSize)
            queue.Enqueue((start, Math.Min(ChunkSize, asset.Size - start)));
        var connections = Math.Min(MaxConnections, Math.Min(queue.Count, Math.Max(2, sources.Length)));

        using var handle = File.OpenHandle(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, asset.Size);
        var watch = Stopwatch.StartNew();
        long completed = 0;
        var reportGate = new object();

        async Task RunWorkerAsync(int index)
        {
            while (queue.TryDequeue(out var range))
            {
                var attempt = 0;
                while (true)
                {
                    var source = sources[(index + attempt) % sources.Length];
                    try
                    {
                        await CopyRangeFromAsync(http, source.Url, handle, range.Start, range.Length, ct).ConfigureAwait(false);
                        var total = Interlocked.Add(ref completed, range.Length);
                        var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
                        lock (reportGate)
                            progress(new($"首次下载{label} {total / 1048576d:F1}/{asset.Size / 1048576d:F1} MB（{total * 100 / asset.Size}%，{total / seconds / 1048576d:F1} MB/s）",
                                total / (double)asset.Size));
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (SpeechSourceTooSlowException) when (range.Length > MinimumChunk)
                    {
                        // 卡住的分段对半拆开交回队列，让其他连接从更快的镜像同时补齐，避免拖尾。
                        queue.Enqueue((range.Start, range.Length / 2));
                        queue.Enqueue((range.Start + range.Length / 2, range.Length - range.Length / 2));
                        break;
                    }
                    catch (Exception)
                    {
                        if (++attempt >= sources.Length * 2)
                            throw new IOException($"语音资源 {range.Start} 起的分段多次下载失败。");
                    }
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, connections).Select(RunWorkerAsync)).ConfigureAwait(false);
    }

    private static async Task CopyRangeFromAsync(HttpClient http, string url, SafeFileHandle handle,
        long offset, long length, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("AIIsland-Speech/2.0");
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new InvalidOperationException("下载源不支持分段传输。");
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        var buffer = new byte[65536];
        var watch = Stopwatch.StartNew();
        long filled = 0;
        while (filled < length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - filled)), idle.Token).ConfigureAwait(false);
            if (count <= 0) throw new IOException("下载源提前结束传输。");
            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, count), offset + filled, idle.Token).ConfigureAwait(false);
            filled += count;
            var seconds = watch.Elapsed.TotalSeconds;
            if (seconds >= SlowGrace.TotalSeconds && filled / seconds < MinimumBytesPerSecond)
                throw new SpeechSourceTooSlowException(filled / seconds);
        }
    }
}
