using System.Diagnostics;
using System.Net;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.WebSearch;

namespace ClassIsland.AISmartClass.Services.WebFetch;

/// <summary>
/// 站点内置的 Tavily 抓取（<c>GET {base}/tavily/extract?url=...</c>）：本地抓不到时的第一道兜底。
/// 服务端取页面并返回 Markdown，能覆盖需要脚本渲染的 SPA；百度系与知乎这类强反爬站点仍可能返回空。
/// <para>
/// 不需要 API Key——鉴权（白名单 / 令牌）由站点侧按部署情况决定；额度由服务端托管，
/// 每次调用按 Tavily 规则计 credit（每 5 个成功 URL 约 1 credit）。
/// </para>
/// </summary>
internal sealed class TavilyExtractProvider
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;

    public TavilyExtractProvider(HttpClient? http = null) => _http = http ?? SharedHttp;

    public async Task<WebFetchResult> ExtractAsync(string url, WebSearchConfig config, CancellationToken ct)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0)
            return WebFetchResult.Fail("URL 为空");

        if (!TryBuildExtractUri(config.Endpoint, url, out var uri))
            return WebFetchResult.Fail("搜索地址格式不正确");

        var timeoutSeconds = config.EffectiveTimeoutSeconds;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await _http
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return WebFetchResult.Fail(DescribeStatus(response.StatusCode));

            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var parsed = Parse(body, url);

            stopwatch.Stop();
            Logger.Info(parsed.Success
                ? $"站点 Tavily 抓取成功：{url} 标题=\"{parsed.Title}\" 正文 {parsed.Text.Length} 字，耗时 {stopwatch.ElapsedMilliseconds}ms"
                : $"站点 Tavily 抓取失败：{url} 原因={parsed.Error}");

            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return WebFetchResult.Fail($"超过 {timeoutSeconds} 秒未返回");
        }
        catch (HttpRequestException ex)
        {
            return WebFetchResult.Fail($"无法连接站点：{ex.Message}");
        }
    }

    /// <summary>由搜索地址拼出抓取地址：把末尾的 <c>/search</c> 换成 <c>/extract</c>。</summary>
    internal static bool TryBuildExtractUri(string endpoint, string url, out Uri uri)
    {
        uri = null!;
        if (!OpenSerpSearchProvider.TryBuildSearchUri(endpoint, "tavily", "x", 1, out var searchUri, out _))
            return false;

        const string searchSuffix = "/search";
        var path = searchUri.AbsolutePath;
        if (!path.EndsWith(searchSuffix, StringComparison.OrdinalIgnoreCase))
            return false;

        uri = new UriBuilder(searchUri)
        {
            Path = path[..^searchSuffix.Length] + "/extract",
            Query = "url=" + Uri.EscapeDataString(url)
        }.Uri;
        return true;
    }

    /// <summary>
    /// 解析 <c>{ results: [{ url, raw_content }] }</c>。空数组表示站点没能取到正文
    /// （反爬、需要登录、SPA 无内容），按失败处理交给下一道兜底。
    /// </summary>
    internal static WebFetchResult Parse(string body, string url)
    {
        if (string.IsNullOrWhiteSpace(body))
            return WebFetchResult.Fail("返回内容为空");

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return WebFetchResult.Fail("返回内容不是 JSON 对象");

            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array)
            {
                return WebFetchResult.Fail("返回 JSON 缺少 results 数组");
            }

            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("raw_content", out var raw) ||
                    raw.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var content = raw.GetString()?.Trim() ?? "";
                if (content.Length == 0) continue;

                if (content.Length > WebFetchService.MaxTextLength)
                    content = content[..WebFetchService.MaxTextLength] + "…";

                return new WebFetchResult(true, ExtractTitle(content, url), content, url, null);
            }

            return WebFetchResult.Fail("站点未能提取页面正文（页面被反爬拦截或需要登录）");
        }
        catch (JsonException)
        {
            return WebFetchResult.Fail("返回内容不是合法 JSON");
        }
    }

    /// <summary>标题优先取 Markdown 首个一级标题，没有就用站点域名。</summary>
    private static string ExtractTitle(string markdown, string url)
    {
        foreach (var line in markdown.Split('\n', 8))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                var title = trimmed[2..].Trim();
                if (title.Length > 0)
                    return title.Length <= 200 ? title : title[..200];
            }
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
    }

    private static string DescribeStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"站点拒绝了抓取请求（{(int)status}）：请检查 IP 白名单与访问令牌",
        HttpStatusCode.NotFound => "接口不存在（404）：请确认实例已启用 tavily 引擎",
        HttpStatusCode.TooManyRequests => "Tavily 额度或 QPS 已达上限（429）",
        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
            $"上游 Tavily 暂时不可用（{(int)status}）",
        _ => $"HTTP {(int)status} 状态异常"
    };
}
