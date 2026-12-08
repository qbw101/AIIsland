using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record SpeechAsset(string Name, string Url, long Size, string Sha256, string[]? Mirrors = null)
{
    /// <summary>Domestic mirrors in preset order, with the official URL as the last resort.</summary>
    internal string[] Sources()
        => (Mirrors ?? []).Append(Url).Distinct(StringComparer.Ordinal).ToArray();
}

/// <summary>A download URL with the throughput measured for its host, in bytes per second.</summary>
internal sealed record SpeechSource(string Url, double BytesPerSecond);

/// <summary>Thrown when a source delivers far less than measured and another source is still available.</summary>
internal sealed class SpeechSourceTooSlowException(double bytesPerSecond)
    : Exception($"下载速度仅 {bytesPerSecond / 1024:F0} KB/s")
{
    public double BytesPerSecond { get; } = bytesPerSecond;
}

/// <summary>Mirrors reachable from mainland China; preset order only matters when speeds are equal.</summary>
internal static class SpeechMirrors
{
    // 2026-11 实测：GitHub 加速普遍只有 150~400 KB/s，直连几乎不可用；hf-mirror.com 可达 20 MB/s 以上。
    internal static string[] GitHub(string url) =>
    [
        "https://gh.nxnow.top/" + url,
        "https://hk.gh-proxy.com/" + url,
        "https://gh-proxy.com/" + url,
        "https://ghproxy.net/" + url,
        "https://gh-proxy.org/" + url
    ];

    internal static string[] HuggingFace(string repository, string revision, string file) =>
    [
        $"https://hf-mirror.com/{repository}/resolve/{revision}/{file}",
        $"https://hf-mirror.net/{repository}/resolve/{revision}/{file}"
    ];
}

/// <summary>
/// Ranks download sources before the first transfer and keeps checking real throughput while downloading.
/// Tiny files skip probing, and each host is measured at most once per preparation.
/// </summary>
internal sealed class SpeechSourceSelector(HttpClient client, TimeSpan? probeBudget = null,
    long probeMinSize = 4L * 1024 * 1024, TimeSpan? slowSourceGrace = null)
{
    private const int ProbeBytes = 256 * 1024;
    private const double MinimumBytesPerSecond = 120 * 1024;
    private readonly Dictionary<string, double> _throughput = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _budget = probeBudget ?? TimeSpan.FromSeconds(2);

    /// <summary>How long a transfer may run before an underperforming source is abandoned.</summary>
    public TimeSpan SlowSourceGrace { get; } = slowSourceGrace ?? TimeSpan.FromSeconds(5);

    public async Task<SpeechSource[]> OrderAsync(SpeechAsset asset, string label, Action<SpeechPreparation> progress, CancellationToken ct)
    {
        var urls = asset.Sources();
        if (urls.Length < 2 || asset.Size < probeMinSize)
            return urls.OrderByDescending(url => _throughput.GetValueOrDefault(HostOf(url)))
                .Select(url => new SpeechSource(url, _throughput.GetValueOrDefault(HostOf(url)))).ToArray();
        var unknown = urls.Where(url => !_throughput.ContainsKey(HostOf(url))).DistinctBy(HostOf).ToArray();
        if (unknown.Length > 0)
        {
            progress(new($"正在测速{label}下载源（{unknown.Length} 个）…"));
            var measured = await Task.WhenAll(unknown.Select(url => ProbeAsync(url, ct))).ConfigureAwait(false);
            foreach (var (host, speed) in measured) _throughput[host] = speed;
        }
        ct.ThrowIfCancellationRequested();
        // OrderByDescending 是稳定排序，速度相同时保持镜像列表的预设优先级。
        return urls.OrderByDescending(url => _throughput.GetValueOrDefault(HostOf(url)))
            .Select(url => new SpeechSource(url, _throughput.GetValueOrDefault(HostOf(url)))).ToArray();
    }

    /// <summary>
    /// 256 KiB 试读只能测到突发速度，真实传输掉下来时要换源：实际速度不足试读成绩的四成说明镜像在“虚标”；
    /// 或者当前已经低于 120 KB/s 且下一个来源至少快五成才值得放弃已下载的部分。速度相近的镜像之间不切换。
    /// </summary>
    public bool PreferAnotherSource(double bytesPerSecond, double measuredBytesPerSecond, double bestRemainingBytesPerSecond)
    {
        if (bytesPerSecond <= 0 || measuredBytesPerSecond <= 0) return false;
        if (bytesPerSecond < measuredBytesPerSecond * 0.4) return true;
        return bytesPerSecond < MinimumBytesPerSecond && bestRemainingBytesPerSecond >= bytesPerSecond * 1.5;
    }

    internal static string HostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    /// <summary>Reads a small range and returns bytes per second; any failure ranks the source last.</summary>
    private async Task<(string Host, double BytesPerSecond)> ProbeAsync(string url, CancellationToken ct)
    {
        var host = HostOf(url);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_budget);
        var watch = Stopwatch.StartNew();
        long received = 0;
        var failed = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("AIIsland-Speech/2.0");
            request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) failed = true;
            else
            {
                await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                var buffer = new byte[16384];
                while (received < ProbeBytes)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, ProbeBytes - received)), budget.Token).ConfigureAwait(false);
                    if (count <= 0) break;
                    received += count;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            // 慢镜像在预算内读不完是常态：只要已经收到数据，就按已收到的字节估算速度，不能判成 0。
        }
        watch.Stop();
        if (failed || received == 0) return (host, 0);
        return (host, received / Math.Max(watch.Elapsed.TotalSeconds, 0.001));
    }
}
