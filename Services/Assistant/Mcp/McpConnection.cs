using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed class McpConnection : IAsyncDisposable
{
    private static readonly string[] ProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxMessage = 1024 * 1024;
    private readonly Process? _process;
    private readonly TextReader? _stdout;
    private readonly HttpClient? _http;
    private readonly Uri? _endpoint;
    private readonly string? _bearer;
    private string? _session;
    private string? _protocol;
    private long _nextId;

    internal JsonElement Capabilities { get; private set; }
    internal string? ServerVersion { get; private set; }
    internal bool IsAlive
    {
        get
        {
            try { return _process?.HasExited != true; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
    }

    internal McpConnection(McpServerSettings settings, Func<HttpClient> createHttp, string? bearerToken = null)
    {
        if (settings.Transport == McpTransport.StreamableHttp)
        {
            _endpoint = new Uri(settings.Address);
            _bearer = bearerToken;
            if (_bearer == null && (settings.UseLocalToken || !string.IsNullOrEmpty(settings.BearerEnvironment)))
                throw new McpDependencyException("缺少 MCP Token，请在扩展管理中点击「设置 Token」。");
            _http = createHttp();
            return;
        }

        if (!File.Exists(settings.Address)) throw new McpDependencyException("已安装但缺依赖：找不到本地服务程序。");
        var start = new ProcessStartInfo(settings.Address)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(settings.Address)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8
        };
        foreach (var arg in settings.Arguments) start.ArgumentList.Add(arg);
        var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException();
            _process = process;
            _stdout = process.StandardOutput;
            _ = DrainErrorsAsync(process.StandardError);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            StopProcess(process);
            throw new McpDependencyException("已安装但缺依赖：无法启动本地服务，请检查程序、运行时和参数。");
        }
    }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new
        {
            protocolVersion = ProtocolVersions[0],
            capabilities = new { },
            clientInfo = new { name = "AIIsland", version = typeof(McpConnection).Assembly.GetName().Version?.ToString() ?? "2" }
        }, ct).ConfigureAwait(false);
        _protocol = String(result, "protocolVersion");
        if (_protocol == null || !ProtocolVersions.Contains(_protocol))
            throw new InvalidDataException("MCP 服务返回了不兼容的协议版本。");
        Capabilities = result.GetProperty("capabilities");
        if (Capabilities.ValueKind != JsonValueKind.Object) throw new InvalidDataException("MCP 服务能力格式无效。");
        if (result.TryGetProperty("serverInfo", out var info) && String(info, "version") is { Length: <= 80 } version)
            ServerVersion = version;
        await SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" }, null, ct).ConfigureAwait(false);
    }

    internal Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        var id = ++_nextId;
        return SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, id, ct);
    }

    private async Task<JsonElement> SendAsync(object message, long? id, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(message);
        if (json.Length > MaxMessage) throw new InvalidDataException("MCP 请求超过大小上限。");
        if (_http != null)
        {
            try { return await SendHttpAsync(json, id, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && id is { } requestId && _protocol != null)
            {
                await NotifyCancellationAsync(requestId).ConfigureAwait(false);
                throw;
            }
        }

        using var abort = ct.Register(() => KillProcess(_process!));
        ct.ThrowIfCancellationRequested();
        await WriteStdioAsync(json, ct).ConfigureAwait(false);
        if (id == null) return default;
        // A reader may buffer subsequent notifications, so it is kept for the lifetime of the transport.
        while (await ReadStdioLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            using var packet = JsonDocument.Parse(line);
            if (TryResponse(packet.RootElement, id.Value, out var result)) return result;
            if (PeerResponse(packet.RootElement) is { } response) await WriteStdioAsync(response, ct).ConfigureAwait(false);
        }
        throw new IOException("本地 MCP 服务已退出或关闭了标准输出。");
    }

    private BoundedLineReader? _stdioLines;
    private ValueTask<string?> ReadStdioLineAsync(CancellationToken ct) =>
        (_stdioLines ??= new BoundedLineReader(_stdout!)).ReadAsync(ct);

    private async Task WriteStdioAsync(string json, CancellationToken ct)
    {
        await _process!.StandardInput.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
        await _process.StandardInput.WriteAsync("\n".AsMemory(), ct).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    private HttpRequestMessage HttpRequest(HttpMethod method)
    {
        var request = new HttpRequestMessage(method, _endpoint);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (_protocol != null) request.Headers.Add("MCP-Protocol-Version", _protocol);
        if (_session != null) request.Headers.Add("Mcp-Session-Id", _session);
        if (_bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        return request;
    }

    private async Task<JsonElement> SendHttpAsync(string json, long? id, CancellationToken ct)
    {
        using var request = HttpRequest(HttpMethod.Post);
        request.Content = new StringContent(json, Utf8, "application/json");
        using var response = await _http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "MCP 身份验证失败，请检查服务凭据与访问权限。",
                HttpStatusCode.NotFound when _session != null => "MCP 会话已过期，请重新连接。",
                _ => $"MCP 服务返回 HTTP {(int)response.StatusCode}，请检查 Streamable HTTP 地址。"
            }, null, response.StatusCode);
        if (_protocol == null && response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
        {
            _session = sessions.FirstOrDefault();
            if (_session == null || _session.Length is 0 or > 512 || _session.Any(ch => ch is < '!' or > '~'))
                throw new InvalidDataException("MCP 会话标识无效。");
        }
        if (id == null) return default;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(stream, Utf8);
            var lines = new BoundedLineReader(reader);
            var data = new StringBuilder();
            while (await lines.ReadAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal) || line == "data")
                {
                    var field = line.Length <= 5 ? "" : line[5..];
                    data.Append(field.StartsWith(' ') ? field[1..] : field).Append('\n');
                    if (data.Length > MaxMessage) throw new InvalidDataException("MCP 事件超过大小上限。");
                }
                else if (line.Length == 0 && data.Length > 0)
                {
                    var eventData = data.ToString();
                    data.Clear();
                    if (string.IsNullOrWhiteSpace(eventData)) continue;
                    using var packet = JsonDocument.Parse(eventData);
                    if (TryResponse(packet.RootElement, id.Value, out var result)) return result;
                    if (PeerResponse(packet.RootElement) is { } reply)
                        await SendHttpAsync(reply, null, ct).ConfigureAwait(false);
                }
            }
        }
        else if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int length;
            while ((length = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (body.Length + length > MaxMessage) throw new InvalidDataException("MCP 响应超过大小上限。");
                body.Write(buffer, 0, length);
            }
            using var packet = JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length));
            if (TryResponse(packet.RootElement, id.Value, out var result)) return result;
        }
        throw new InvalidDataException("MCP 服务未返回对应请求的有效 JSON-RPC 响应。");
    }

    private async Task NotifyCancellationAsync(long requestId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var notification = JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId } });
        try { await SendHttpAsync(notification, null, deadline.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
    }

    private static bool TryResponse(JsonElement packet, long id, out JsonElement result)
    {
        result = default;
        if (String(packet, "jsonrpc") != "2.0" || !packet.TryGetProperty("id", out var identifier) ||
            identifier.ValueKind != JsonValueKind.Number || !identifier.TryGetInt64(out var actual) || actual != id ||
            packet.TryGetProperty("method", out _)) return false;
        if (packet.TryGetProperty("error", out var error))
            throw new McpRpcException(error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) ? number : 0);
        if (!packet.TryGetProperty("result", out var payload) || payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("MCP JSON-RPC 结果格式无效。");
        result = payload.Clone();
        return true;
    }

    internal static string? String(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? PeerResponse(JsonElement packet)
    {
        if (String(packet, "jsonrpc") != "2.0" || String(packet, "method") is not { } method ||
            !packet.TryGetProperty("id", out var id) || id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return null;
        return method == "ping"
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { } })
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
    }

    private static async Task DrainErrorsAsync(TextReader reader)
    {
        var buffer = new char[4096];
        try { while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) > 0) { } }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_process != null)
        {
            try
            {
                _process.StandardInput.Close();
                using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
            finally { StopProcess(_process); }
        }
        if (_http == null) return;
        try
        {
            if (_session != null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var request = HttpRequest(HttpMethod.Delete);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or ArgumentException) { }
        finally { _http.Dispose(); }
    }

    private static void StopProcess(Process process)
    {
        try { KillProcess(process); }
        finally { process.Dispose(); }
    }

    private static void KillProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private sealed class BoundedLineReader(TextReader reader)
    {
        private readonly char[] _buffer = new char[4096];
        private int _offset;
        private int _length;
        private bool _skipLf;

        internal async ValueTask<string?> ReadAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_offset == _length)
                {
                    _offset = 0;
                    _length = await reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (_length == 0) return line.Length == 0 ? null : line.ToString();
                }
                if (_skipLf)
                {
                    _skipLf = false;
                    if (_buffer[_offset] == '\n' && ++_offset == _length) continue;
                }
                var newline = _buffer.AsSpan(_offset, _length - _offset).IndexOfAny('\r', '\n');
                var end = newline < 0 ? _length : _offset + newline;
                if (line.Length + end - _offset > MaxMessage) throw new InvalidDataException("MCP 消息超过大小上限。");
                line.Append(_buffer, _offset, end - _offset);
                _offset = newline < 0 ? end : end + 1;
                if (newline < 0) continue;
                _skipLf = _buffer[end] == '\r';
                return line.ToString();
            }
        }

    }
}

internal sealed class McpDependencyException(string message) : Exception(message);
internal sealed class McpRpcException(int code) : Exception($"MCP 服务拒绝了请求（JSON-RPC {code}）。");
