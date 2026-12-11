using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Progress = ClassIsland.AISmartClass.Services.Assistant.Agent.AgentHostRuntimeInstaller.Progress;

namespace ClassIsland.AISmartClass.Services.Assistant.Agent;

internal static class AgentHostRuntimeDownload
{
    internal sealed record Release(Version Version, Uri Archive, string Sha512);

    private const int ProbeBytes = 128 * 1024;
    private const long MaxArchiveBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
    private static readonly string[] ReleaseIndexes =
    [
        "https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json",
        "https://raw.githubusercontent.com/dotnet/core/main/release-notes/8.0/releases.json",
        "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json"
    ];

    internal static async Task<Release> ResolveAsync(HttpClient client, string rid, CancellationToken ct)
    {
        Exception? lastFailure = null;
        foreach (var index in ReleaseIndexes)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                using var stream = await client.GetStreamAsync(index, timeout.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
                return ReadRelease(document.RootElement, rid);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or IOException
                or OperationCanceledException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException))
            {
                lastFailure = ex;
            }
        }
        throw new HttpRequestException("Unable to read the official .NET runtime release information.", lastFailure);
    }

    internal static async Task DownloadAsync(HttpClient client, Release release, string rid, string destination,
        Action<Progress>? report, CancellationToken ct)
    {
        var sources = SourcesFor(release, rid).ToArray();
        report?.Invoke(new("正在测速并选择 .NET 运行时下载源…"));
        var fastest = await FindFastestAsync(client, sources, rid, ct).ConfigureAwait(false);
        if (fastest != null)
            sources = [fastest, .. sources.Where(source => source != fastest)];

        Exception? lastFailure = null;
        InvalidDataException? verificationFailure = null;
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DownloadFromAsync(client, release, source, destination, report, ct).ConfigureAwait(false);
                return;
            }
            catch (InvalidDataException ex) { verificationFailure = ex; }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException))
            {
                lastFailure = ex;
            }
        }
        if (verificationFailure != null) throw verificationFailure;
        throw new HttpRequestException("No source could download the .NET runtime.", lastFailure);
    }

    private static IEnumerable<Uri> SourcesFor(Release release, string rid)
    {
        yield return release.Archive;
        var file = Path.GetFileName(release.Archive.AbsolutePath);
        var cdn = new Uri($"https://builds.dotnet.microsoft.com/dotnet/Runtime/{release.Version}/{file}");
        var storage = new Uri($"https://dotnetcli.blob.core.windows.net/dotnet/Runtime/{release.Version}/{file}");
        if (cdn != release.Archive) yield return cdn;
        if (storage != release.Archive) yield return storage;
        if (!rid.StartsWith("osx-", StringComparison.Ordinal)) yield break;
        yield return new($"https://mirror.nju.edu.cn/macports/distfiles/dotnet-runtime-8/{file}");
        yield return new($"https://mirrors.tuna.tsinghua.edu.cn/macports/distfiles/dotnet-runtime-8/{file}");
        yield return new($"https://distfiles.macports.org/dotnet-runtime-8/{file}");
    }

    private static async Task<Uri?> FindFastestAsync(HttpClient client, Uri[] sources, string rid, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var probes = sources.Select(source => ProbeAsync(client, source, rid, timeout.Token)).ToList();
        try
        {
            while (probes.Count > 0)
            {
                var completed = await Task.WhenAny(probes).ConfigureAwait(false);
                probes.Remove(completed);
                if (await completed.ConfigureAwait(false) is { } source) return source;
            }
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally { timeout.Cancel(); }
    }

    private static async Task<Uri?> ProbeAsync(HttpClient client, Uri source, string rid, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var prefix = new byte[ProbeBytes];
            var read = await stream.ReadAtLeastAsync(prefix.AsMemory(), prefix.Length, false, ct).ConfigureAwait(false);
            var archiveSignature = rid.StartsWith("win-", StringComparison.Ordinal)
                ? prefix.AsSpan(0, read).StartsWith(new byte[] { 0x50, 0x4b, 0x03, 0x04 })
                : prefix.AsSpan(0, read).StartsWith(new byte[] { 0x1f, 0x8b });
            return archiveSignature ? source : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { return null; }
    }

    private static async Task DownloadFromAsync(HttpClient client, Release release, Uri source, string destination,
        Action<Progress>? report, CancellationToken ct)
    {
        var message = $"正在下载 .NET {release.Version} 运行时 · {source.Host}";
        report?.Invoke(new(message, BytesReceived: 0));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);
        using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        if (total is > MaxArchiveBytes) throw new InvalidDataException("The runtime archive exceeds the maximum expected size.");
        await using var download = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        await using var archive = File.Create(destination);
        var buffer = new byte[ProbeBytes];
        var timer = Stopwatch.StartNew();
        long bytes = 0;
        while (true)
        {
            idle.CancelAfter(IdleTimeout);
            int read;
            try { read = await download.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false); }
            catch (IOException ex) { throw new HttpRequestException("Runtime transfer interrupted.", ex); }
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            bytes += read;
            if (bytes > MaxArchiveBytes) throw new InvalidDataException("The runtime archive exceeds the maximum expected size.");
            await archive.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            if (timer.ElapsedMilliseconds < 150) continue;
            report?.Invoke(new(message, BytesReceived: bytes, TotalBytes: total));
            timer.Restart();
        }
        report?.Invoke(new(message, BytesReceived: bytes, TotalBytes: total));
        report?.Invoke(new("正在校验微软官方运行时文件…"));
        archive.Position = 0;
        var digest = await SHA512.HashDataAsync(archive, ct).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexString(digest), release.Sha512, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The runtime archive does not match the published SHA-512.");
    }

    private static Release ReadRelease(JsonElement index, string rid)
    {
        var extension = rid.StartsWith("win-", StringComparison.Ordinal) ? "zip" : "tar.gz";
        if (!Version.TryParse(index.GetProperty("latest-runtime").GetString(), out var version)
            || version.Major != AgentHostRuntime.RequiredMajor || version.Minor != 0)
            throw new InvalidDataException("Invalid .NET runtime version.");

        foreach (var release in index.GetProperty("releases").EnumerateArray())
        {
            if (!release.TryGetProperty("runtime", out var runtime)
                || runtime.ValueKind != JsonValueKind.Object
                || runtime.GetProperty("version").GetString() != version.ToString()) continue;
            foreach (var file in runtime.GetProperty("files").EnumerateArray())
            {
                if (file.GetProperty("rid").GetString() != rid
                    || !Uri.TryCreate(file.GetProperty("url").GetString(), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0
                    || url.Host is not ("builds.dotnet.microsoft.com" or "dotnetcli.blob.core.windows.net" or "download.visualstudio.microsoft.com")
                    || !url.AbsolutePath.EndsWith($"/dotnet-runtime-{version}-{rid}.{extension}", StringComparison.Ordinal)) continue;
                var hash = file.GetProperty("hash").GetString();
                if (hash is { Length: 128 } && hash.All(Uri.IsHexDigit)) return new(version, url, hash);
            }
        }
        throw new InvalidDataException("No verified .NET runtime archive was found for the current architecture.");
    }
}
