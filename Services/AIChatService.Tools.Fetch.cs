using ClassIsland.AISmartClass.Services.WebFetch;
using ClassIsland.AISmartClass.Services.WebSearch;

namespace ClassIsland.AISmartClass.Services;

/// <summary>
/// web_fetch 的执行与远端兜底：本地抓取失败后依次尝试站点 Tavily extract 与 DeepSeek Fetch。
/// 从 <c>AIChatService.Tools.Execution.cs</c> 拆出，避免单文件过长。
/// </summary>
public partial class AIChatService
{
    internal static string NormalizeFetchCacheKey(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
            return new UriBuilder(uri) { Fragment = "" }.Uri.AbsoluteUri;
        return url;
    }

    /// <summary>
    /// 执行一次 web_fetch：打开网页、提炼正文、按防注入边界回传。
    /// 抓取预算独立于搜索（上限 2 次）；失败如实告知模型，禁止编造页面内容。
    /// </summary>
    private async Task<ToolExecution> ExecuteWebFetchAsync(
        ChatToolCall call,
        WebSearchService search,
        ToolExecutionBudget budget,
        CancellationToken ct, bool directDeepSeek = false)
    {
        var url = ExtractFetchUrl(call.Arguments);
        if (url.Length == 0)
        {
            return new ToolExecution(
                "web_fetch 缺少有效的 url 参数（需要以 http:// 或 https:// 开头的完整链接）。请改用 web_search 检索。",
                Array.Empty<WebSearchItem>(), ToolKind.None, "") { Failed = true };
        }

        if (!budget.TryReserveFetch())
        {
            Logger.Info($"单次对话打开网页次数已达上限，跳过 {url}");
            return new ToolExecution(
                "本轮打开网页次数已达上限（2 次），请基于已获得的资料回答。",
                Array.Empty<WebSearchItem>(), ToolKind.None, url);
        }

        var fetcher = WebFetch;
        if (fetcher == null && !directDeepSeek)
        {
            return new ToolExecution(
                "网页抓取服务未初始化。请基于已获得的资料回答。",
                Array.Empty<WebSearchItem>(), ToolKind.None, url) { Failed = true };
        }

        // 抓取超时跟随设置页的「检索超时」，WebFetchService 内部保证下限
        var config = search.CurrentConfig;
        var timeoutSeconds = Math.Max(5, config.EffectiveTimeoutSeconds);

        WebFetchResult fetched;
        try
        {
            fetched = directDeepSeek
                ? await TryDeepSeekFetchAsync(url, config, ct).ConfigureAwait(false)
                    ?? WebFetchResult.Fail("DeepSeek Fetch 未初始化或不可用")
                : await fetcher!.FetchAsync(url, timeoutSeconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 兜底：抓取服务本应自行吞掉预期异常；走到这里说明是意料之外的情况，
            // 仍然只降级不抛出，避免一次抓取把整轮对话打挂。
            Logger.Error(ex, $"本地抓取网页时出现未预期异常：{url}");
            fetched = WebFetchResult.Fail($"抓取出错：{ex.Message}");
        }

        var failures = new List<string>();
        if (!fetched.Success)
            failures.Add(directDeepSeek ? $"DeepSeek {fetched.Error}" : $"本地 {fetched.Error}");

        // 站点内置 Tavily：本地抓不到时的第一道兜底（自有实例、无需 API Key）。
        // 实测能覆盖 SPA（米哈游官网等）；百度系与知乎这类强反爬仍会返回空。
        if (!fetched.Success && !directDeepSeek && TavilyExtract != null)
        {
            try
            {
                var tavily = await TryTavilyExtractAsync(url, config, ct).ConfigureAwait(false);
                if (tavily != null) fetched = tavily;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"站点抓取兜底时出现未预期异常：{url}");
                fetched = WebFetchResult.Fail($"抓取出错：{ex.Message}");
            }

            if (!fetched.Success) failures.Add($"站点 {fetched.Error}");
        }

        if (!fetched.Success && !directDeepSeek)
        {
            WebFetchResult? remote;
            try
            {
                remote = await TryDeepSeekFetchAsync(url, config, ct).ConfigureAwait(false);
                if (remote != null)
                {
                    var remoteItems = remote.Success
                        ? new[] { new WebSearchItem(remote.Title, remote.Url, WebFetchService.BuildSnippet(remote), null) } : [];
                    budget.RememberFetch("deepseek:" + NormalizeFetchCacheKey(url), new ToolExecution(remote.Success
                        ? WebFetchService.FormatForModel(remote) : "DeepSeek 网页抓取失败：" + remote.Error,
                        remoteItems, ToolKind.Fetch, url));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"DeepSeek 抓取兜底时出现未预期异常：{url}");
                remote = WebFetchResult.Fail($"抓取出错：{ex.Message}");
            }

            if (remote is { Success: true }) fetched = remote;
            else if (remote != null) failures.Add($"DeepSeek {remote.Error}");
        }

        if (!fetched.Success)
        {
            var detail = string.Join("；", failures);
            Logger.Info($"打开网页失败（{url}）：{detail}");
            return new ToolExecution(
                $"网页打开失败：{detail}。请基于已有资料回答，不要编造页面内容。",
                Array.Empty<WebSearchItem>(), ToolKind.Fetch, url) { Failed = true };
        }

        Logger.Info($"打开网页成功：{url} 标题=\"{fetched.Title}\" 正文 {fetched.Text.Length} 字");
        var items = new[]
        {
            new WebSearchItem(fetched.Title, fetched.Url, WebFetchService.BuildSnippet(fetched), null)
        };

        return new ToolExecution(WebFetchService.FormatForModel(fetched), items, ToolKind.Fetch, url);
    }

    /// <summary>
    /// 本地抓取失败后的兜底：只有设置里开了 DeepSeek 兜底、且接口是官方地址时才发起。
    /// 返回 null 表示没有可用的兜底通道。
    /// </summary>
    private async Task<WebFetchResult?> TryDeepSeekFetchAsync(
        string url, WebSearchConfig config, CancellationToken ct)
    {
        if (DeepSeekFetch == null || !config.EnableDeepSeekFallback) return null;
        if (!DeepSeekSearchProvider.TryBuildApiUri(config.AiEndpoint, "/v1/tools/fetch", out _)) return null;
        // Remote fetch must not become a way around the local public-URL boundary.
        if (!WebFetchService.TryNormalizeUrl(url, out var uri, out var error)) return WebFetchResult.Fail(error);
        using var validation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        validation.CancelAfter(TimeSpan.FromSeconds(config.EffectiveTimeoutSeconds));
        try
        {
            if (!await WebFetchService.IsHostAllowedAsync(uri, validation.Token).ConfigureAwait(false))
                return WebFetchResult.Fail("不允许访问本机、内网或保留地址");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return WebFetchResult.Fail("目标地址校验超时"); }

        Logger.Info($"调用 DeepSeek 官方抓取：{url}");
        return await DeepSeekFetch.FetchAsync(url, config, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 站点内置 Tavily 抓取。与 DeepSeek 兜底共用同一套公网地址校验：
    /// 自建实例能访问内网，不能让它变成绕过本地 SSRF 边界的代理。
    /// </summary>
    private async Task<WebFetchResult?> TryTavilyExtractAsync(
        string url, WebSearchConfig config, CancellationToken ct)
    {
        if (TavilyExtract == null) return null;
        if (!WebFetchService.TryNormalizeUrl(url, out var uri, out var error)) return WebFetchResult.Fail(error);

        using var validation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        validation.CancelAfter(TimeSpan.FromSeconds(config.EffectiveTimeoutSeconds));
        try
        {
            if (!await WebFetchService.IsHostAllowedAsync(uri, validation.Token).ConfigureAwait(false))
                return WebFetchResult.Fail("不允许访问本机、内网或保留地址");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return WebFetchResult.Fail("目标地址校验超时");
        }

        Logger.Info($"本地抓取失败，改用站点 Tavily 抓取：{url}");
        return await TavilyExtract.ExtractAsync(url, config, ct).ConfigureAwait(false);
    }
}
