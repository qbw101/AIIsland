using System.Diagnostics;
using System.Net;

namespace ClassIsland.AISmartClass.Services.WebSearch;

/// <summary>
/// 站点内置的 Tavily 引擎（<c>GET {base}/tavily/search?text=...&amp;limit=N</c>）。
/// Tavily 是 API 型搜索引擎，结果质量稳定，作为 OpenSERP 浏览器引擎（bing / baidu）之后的第二道检索。
/// <para>
/// 返回结构与 bing 等引擎完全一致，解析直接复用 <see cref="OpenSerpSearchProvider"/>，
/// 因此广告/碎片/相关性过滤一并生效。额度由服务端按 key 托管（990 credits/月、1 QPS），
/// 客户端不做额外限流——被限流时服务端返回 429，这里按失败处理交给下一个提供者。
/// </para>
/// </summary>
internal sealed class TavilySearchProvider : IWebSearchProvider
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;

    /// <param name="http">为 null 时使用共享实例；测试可注入带假消息处理器的 HttpClient。</param>
    public TavilySearchProvider(HttpClient? http = null) => _http = http ?? SharedHttp;

    public string Name => "Tavily";

    public bool IsConfigured(WebSearchConfig config) => !string.IsNullOrWhiteSpace(config.Endpoint);

    public async Task<WebSearchResponse> SearchAsync(string query, WebSearchConfig config, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return WebSearchResponse.Fail("搜索关键词为空");

        if (!OpenSerpSearchProvider.TryBuildSearchUri(
                config.Endpoint, "tavily", query, config.EffectiveMaxResults, out var uri, out _))
        {
            return WebSearchResponse.Fail("搜索地址格式不正确，应形如 http://search.qbwnas.top");
        }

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
                return WebSearchResponse.Fail(DescribeStatus(response.StatusCode));

            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var parsed = OpenSerpSearchProvider.Parse(body, query, config.EffectiveMaxResults);

            stopwatch.Stop();
            Logger.Info(parsed.Success
                ? $"Tavily 检索成功：关键词=\"{query}\" 有效 {parsed.Items.Count} 条，耗时 {stopwatch.ElapsedMilliseconds}ms"
                : $"Tavily 检索失败：关键词=\"{query}\" 原因={parsed.Error}");

            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return WebSearchResponse.Fail($"超过 {timeoutSeconds} 秒未返回");
        }
        catch (HttpRequestException ex)
        {
            return WebSearchResponse.Fail($"无法连接：{ex.Message}");
        }
    }

    private static string DescribeStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"站点拒绝了 Tavily 请求（{(int)status}）：请检查 IP 白名单与访问令牌",
        HttpStatusCode.TooManyRequests => "Tavily 额度或 QPS 已达上限（429）",
        HttpStatusCode.NotFound => "接口不存在（404）：请确认实例已启用 tavily 引擎",
        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
            $"上游 Tavily 暂时不可用（{(int)status}）",
        _ => $"HTTP {(int)status} 状态异常"
    };
}
