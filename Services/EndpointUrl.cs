namespace ClassIsland.AISmartClass.Services;

/// <summary>
/// 接口地址规范化工具。
/// 用户经常只填 <c>api.deepseek.com/v1/chat/completions</c>，少了协议头时
/// <see cref="System.Net.Http.HttpRequestMessage"/> 会拿到相对 URI，发送阶段抛
/// “An invalid request URI was provided”。这里统一补全协议头。
/// </summary>
public static class EndpointUrl
{
    /// <summary>
    /// 规范化接口地址：裁掉首尾空白，缺失协议头时按目标主机自动补 http/https。
    /// 空输入返回空串，由调用方决定如何提示。
    /// </summary>
    public static string Normalize(string? endpoint)
    {
        var text = (endpoint ?? string.Empty).Trim();
        if (text.Length == 0) return text;

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        // 本地/内网地址（Ollama、LM Studio、中转服务）通常没有 TLS，走 http 更符合预期
        return IsLocalHost(text) ? $"http://{text}" : $"https://{text}";
    }

    /// <summary>判断地址是否指向本机或内网。</summary>
    private static bool IsLocalHost(string text)
    {
        var authority = text;
        var slash = authority.IndexOf('/');
        if (slash >= 0) authority = authority[..slash];

        // 去掉可能存在的 user:pass@
        var at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];

        // 去掉端口；IPv6 形如 [::1]:8080
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close > 0) authority = authority[1..close];
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            if (colon > 0 && authority.IndexOf(':') == colon) authority = authority[..colon];
        }

        if (authority.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            authority == "::1" ||
            authority.StartsWith("127.", StringComparison.Ordinal))
        {
            return true;
        }

        // 10.0.0.0/8、192.168.0.0/16、172.16.0.0/12
        if (authority.StartsWith("10.", StringComparison.Ordinal) ||
            authority.StartsWith("192.168.", StringComparison.Ordinal))
        {
            return true;
        }

        if (authority.StartsWith("172.", StringComparison.Ordinal))
        {
            var dot = authority.IndexOf('.', 4);
            if (dot > 4 && int.TryParse(authority[4..dot], out var second) &&
                second >= 16 && second <= 31)
            {
                return true;
            }
        }

        return false;
    }
}
