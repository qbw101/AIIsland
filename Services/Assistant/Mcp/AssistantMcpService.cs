using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal enum McpTransport { Stdio, StreamableHttp }
internal enum McpStatus { Disabled, Connecting, Connected, MissingDependency, Error }

internal sealed record McpServerSettings(Guid Id, string Name, McpTransport Transport, string Address,
    string[] Arguments, string BearerEnvironment, int TimeoutSeconds, bool Enabled, bool AllowResources,
    Dictionary<string, string> EnabledTools)
{
    public bool UseLocalToken { get; init; }
    internal static McpServerSettings New() => new(Guid.NewGuid(), "", McpTransport.Stdio, "", [], "", 30, false, false, []);
}

internal sealed record McpToolInfo(string Name, string Description, JsonElement Schema, bool ReadOnly, string Fingerprint);
internal sealed record McpServerInfo(McpServerSettings Settings, McpStatus Status, string? Message, string? Version,
    bool HasResources, IReadOnlyList<McpToolInfo> Tools);

internal sealed record McpImportResult(McpServerInfo Test, bool Added);

internal sealed class AssistantMcpService(Func<string?> configDirectory, Func<HttpClient>? httpFactory = null,
    IMcpCredentialStore? credentialStore = null)
{
    private readonly object _gate = new();
    private readonly IMcpCredentialStore _credentials = credentialStore ?? new McpCredentialStore(configDirectory);
    private readonly Dictionary<Guid, Server> _servers = [];
    private readonly CancellationTokenSource _testLifetime = new();
    private readonly Func<HttpClient> _createHttp = httpFactory ?? (() => new HttpClient(new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan });
    private List<McpServerSettings>? _settings;
    private string? _configurationError;
    private bool _stopped;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const int MaxPages = 20;
    private const int MaxToolCharacters = 24_000;

    internal event Action? Changed;

    internal string? ConfigurationError
    {
        get { lock (_gate) { _ = Settings; return _configurationError; } }
    }

    internal IReadOnlyList<McpServerInfo> Snapshot()
    {
        lock (_gate) return Settings.Select(settings =>
        {
            _servers.TryGetValue(settings.Id, out var server);
            if (server is { Status: McpStatus.Connected, Connection.IsAlive: false })
                return new McpServerInfo(settings, McpStatus.Error, "本地 MCP 进程已退出，请重新连接。", server.Version, false, []);
            return new McpServerInfo(settings, server?.Status ?? (settings.Enabled ? McpStatus.Error : McpStatus.Disabled),
                server?.Message ?? (settings.Enabled && server == null ? "尚未连接。" : null), server?.Version,
                server?.HasResources == true, server?.Tools.Values.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray() ?? []);
        }).ToArray();
    }

    internal async Task SaveAsync(McpServerSettings input)
    {
        input = Normalize(input);
        Server? retired = null;
        var refresh = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            var next = Settings.ToList();
            var index = next.FindIndex(item => item.Id == input.Id);
            var previous = index < 0 ? null : next[index];
            var sameSource = previous != null && SameSource(previous, input);
            input = input with { EnabledTools = sameSource ? previous!.EnabledTools : [],
                AllowResources = sameSource ? input.AllowResources : false,
                UseLocalToken = previous is { UseLocalToken: true, Transport: McpTransport.StreamableHttp }
                    && input.Transport == previous.Transport && input.Address == previous.Address };
            if (index < 0)
            {
                if (next.Count >= 20) throw new InvalidOperationException("最多配置 20 个 MCP 服务。");
                next.Add(input);
            }
            else next[index] = input;
            Persist(next);
            if (previous is { Transport: McpTransport.StreamableHttp, UseLocalToken: true }
                && (input.Transport != previous.Transport || input.Address != previous.Address))
            {
                try { _credentials.Remove(previous); }
                catch (InvalidOperationException) { Logger.Warn("MCP 地址变更后未能清理旧凭据。"); }
            }
            if (!sameSource || !input.Enabled) _servers.Remove(input.Id, out retired);
            refresh = input.Enabled && (!sameSource || previous?.Enabled != true);
        }
        var cleanup = RetireAsync(retired);
        Changed?.Invoke();
        await cleanup.ConfigureAwait(false);
        if (refresh) await RefreshAsync(input.Id).ConfigureAwait(false);
    }

    internal async Task<McpImportResult> ImportAndTestAsync(McpServerSettings input, CancellationToken ct = default,
        string? packageDirectory = null, string? bearerToken = null)
    {
        input = Normalize(input) with { Enabled = false, AllowResources = false, EnabledTools = [], UseLocalToken = false };
        var added = false;
        Server? retired = null;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_stopped, this);
            var existing = packageDirectory == null ? FindImportSource(input) :
                Settings.FirstOrDefault(item => item.Name.Equals(input.Name, StringComparison.OrdinalIgnoreCase));
            if (packageDirectory != null && existing != null)
            {
                var installedPackage = PackageDirectory(existing.Id);
                input = ResolvePackage(input, packageDirectory, installedPackage);
                if (SameSource(existing, input) && (!Directory.Exists(installedPackage) ||
                    (File.GetAttributes(installedPackage) & FileAttributes.ReparsePoint) != 0 ||
                    !AssistantExtensionFiles.SameContents(packageDirectory, installedPackage, ct)))
                    throw new InvalidOperationException("已有同名 MCP 安装，且目录内容不同。请核对 AIIsland 中的副本或改用新的服务名称。");
            }
            if (packageDirectory != null && existing != null && !SameSource(existing, input))
                throw new InvalidOperationException("已存在同名 MCP 服务，请选择其他名称或在设置中编辑现有服务。");
            if (existing != null) input = existing;
            else
            {
                if (Settings.Any(item => item.Id == input.Id || item.Name.Equals(input.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("已存在同名 MCP 服务，请选择其他名称或在设置中编辑现有服务。");
                if (Settings.Count >= 20) throw new InvalidOperationException("最多配置 20 个 MCP 服务。");
                if (packageDirectory == null)
                {
                    if (bearerToken != null) StoreToken(input, bearerToken);
                    input = input with { UseLocalToken = bearerToken != null };
                    try { Persist([.. Settings, input]); }
                    catch
                    {
                        if (bearerToken != null) _credentials.Remove(input);
                        throw;
                    }
                }
                else input = InstallPackage(input, packageDirectory, ct);
                added = true;
            }
            if (!added && bearerToken != null)
            {
                input = UpdateToken(input, bearerToken);
                _servers.Remove(input.Id, out retired);
            }
        }
        if (added || bearerToken != null) Changed?.Invoke();
        await RetireAsync(retired).ConfigureAwait(false);
        return new(await TestAsync(input.Id, ct).ConfigureAwait(false), added);
    }

    private McpServerSettings? FindImportSource(McpServerSettings input)
        => Settings.FirstOrDefault(item => SameSource(item, input))
           ?? Settings.FirstOrDefault(item => input.Transport == McpTransport.StreamableHttp
               && item.Transport == input.Transport && item.Address == input.Address && input.BearerEnvironment.Length == 0
               && item.Name.Equals(input.Name, StringComparison.OrdinalIgnoreCase));

    internal bool HasImportToken(McpServerSettings input)
    {
        lock (_gate)
        {
            try { return BearerToken(FindImportSource(input) ?? input) != null; }
            catch (McpDependencyException) { return false; }
        }
    }

    internal async Task<McpServerInfo> SaveTokenAndTestAsync(McpServerSettings settings, string token)
    {
        Server? retired;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            var current = Settings.SingleOrDefault(item => item.Id == settings.Id);
            if (current == null || !SameSource(current, settings))
                throw new InvalidOperationException("MCP 连接配置已变化，请重新打开 Token 对话框。");
            UpdateToken(current, token);
            _servers.Remove(current.Id, out retired);
        }
        Changed?.Invoke();
        await RetireAsync(retired).ConfigureAwait(false);
        return await TestAsync(settings.Id).ConfigureAwait(false);
    }

    private McpServerSettings UpdateToken(McpServerSettings settings, string token)
    {
        StoreToken(settings, token);
        if (settings.UseLocalToken) return settings;
        var updated = settings with { UseLocalToken = true };
        try { Persist(Settings.Select(item => item.Id == updated.Id ? updated : item).ToList()); }
        catch { _credentials.Remove(settings); throw; }
        return updated;
    }

    private void StoreToken(McpServerSettings settings, string token)
    {
        if (settings.Transport != McpTransport.StreamableHttp || !McpCredentialStore.IsValidToken(token))
            throw new InvalidOperationException("请输入远程 MCP 的有效 Token，无需 Bearer 前缀。");
        _credentials.Save(settings, token);
    }

    private string? BearerToken(McpServerSettings settings)
    {
        if (settings.Transport != McpTransport.StreamableHttp) return null;
        var token = settings.UseLocalToken ? _credentials.Read(settings) : null;
        if (token == null && settings.BearerEnvironment.Length > 0)
        {
            var name = settings.BearerEnvironment;
            token = Environment.GetEnvironmentVariable(name);
            if (OperatingSystem.IsWindows())
                token ??= Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)
                          ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
        }
        return token != null && McpCredentialStore.IsValidToken(token) ? token : null;
    }

    private McpServerSettings InstallPackage(McpServerSettings input, string source, CancellationToken ct)
    {
        var package = PackageDirectory(input.Id);
        var installed = ResolvePackage(input, source, package);
        AssistantExtensionFiles.EnsureDirectory(Path.GetDirectoryName(package)!);
        var staging = Path.Combine(McpDirectory, ".aiisland-mcp-" + Guid.NewGuid().ToString("N"));
        var moved = false;
        try
        {
            AssistantExtensionFiles.CopyDirectory(Path.GetFullPath(source), staging, ct);
            if (!File.Exists(Path.Combine(staging, Path.GetRelativePath(package, installed.Address))))
                throw new InvalidOperationException("复制完成后找不到 MCP 启动程序。");
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, package);
            moved = true;
            Persist([.. Settings, installed]);
            return installed;
        }
        catch
        {
            if (moved) AssistantExtensionFiles.RemoveStaging(package);
            throw;
        }
        finally { if (Directory.Exists(staging)) AssistantExtensionFiles.RemoveStaging(staging); }
    }

    private static McpServerSettings ResolvePackage(McpServerSettings input, string source, string package)
    {
        if (input.Transport != McpTransport.Stdio || !Path.IsPathFullyQualified(source) || !Directory.Exists(source))
            throw new InvalidOperationException("请选择包含启动程序的本机 MCP 文件夹。");
        source = Path.GetFullPath(source);
        if (!AssistantExtensionFiles.IsWithin(source, input.Address) || !File.Exists(input.Address))
            throw new InvalidOperationException("MCP 启动程序必须位于所选文件夹中。");
        string Relocate(string path) => Path.Combine(package, Path.GetRelativePath(source, path));
        return input with { Address = Relocate(input.Address), Arguments = input.Arguments.Select(arg =>
            Path.IsPathFullyQualified(arg) && AssistantExtensionFiles.IsWithin(source, arg) ? Relocate(arg) : arg).ToArray() };
    }

    internal async Task<McpServerInfo> TestAsync(Guid id, CancellationToken ct = default)
    {
        var settings = Snapshot().SingleOrDefault(item => item.Settings.Id == id)?.Settings
            ?? throw new InvalidOperationException("找不到 MCP 服务，请先导入或保存。");
        if (settings.Enabled)
        {
            await RefreshAsync(id, ct).ConfigureAwait(false);
            return Snapshot().SingleOrDefault(item => item.Settings.Id == id)
                ?? throw new InvalidOperationException("MCP 服务已移除。");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _testLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        deadline.Token.ThrowIfCancellationRequested();
        try
        {
            await using var connection = new McpConnection(settings, _createHttp, BearerToken(settings));
            await connection.InitializeAsync(deadline.Token).ConfigureAwait(false);
            var tools = await DiscoverToolsAsync(connection, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new(settings, McpStatus.Connected, null, connection.ServerVersion,
                connection.Capabilities.TryGetProperty("resources", out _), tools.Values.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex) when (IsConnectionError(ex) || ex is McpDependencyException or McpRpcException)
        {
            ct.ThrowIfCancellationRequested();
            var failure = deadline.IsCancellationRequested ? new OperationCanceledException() : ex;
            return new(settings, ex is McpDependencyException ? McpStatus.MissingDependency : McpStatus.Error, ErrorMessage(failure), null, false, []);
        }
    }

    private static bool SameSource(McpServerSettings left, McpServerSettings right) => left.Transport == right.Transport &&
        left.Address == right.Address && left.BearerEnvironment == right.BearerEnvironment && left.Arguments.SequenceEqual(right.Arguments);

    internal async Task RemoveAsync(Guid id)
    {
        Server? retired;
        McpServerSettings removed;
        lock (_gate)
        {
            removed = Settings.SingleOrDefault(item => item.Id == id)
                ?? throw new InvalidOperationException("MCP 服务已移除。");
            Persist(Settings.Where(item => item.Id != id).ToList());
            _servers.Remove(id, out retired);
        }
        var cleanup = RetireAsync(retired);
        Changed?.Invoke();
        await cleanup.ConfigureAwait(false);
        if (removed.UseLocalToken) _credentials.Remove(removed);
    }

    internal void SetToolEnabled(Guid id, string name, bool enabled)
    {
        lock (_gate)
        {
            var current = Settings.Single(item => item.Id == id && item.Enabled);
            var tools = new Dictionary<string, string>(current.EnabledTools, StringComparer.Ordinal);
            if (enabled)
            {
                if (!_servers.TryGetValue(id, out var server) || server.Status != McpStatus.Connected ||
                    !server.Tools.TryGetValue(name, out var tool)) throw new InvalidOperationException("请重新发现 MCP 工具。");
                tools[name] = tool.Fingerprint;
            }
            else tools.Remove(name);
            Persist(Settings.Select(item => item.Id == id ? item with { EnabledTools = tools } : item).ToList());
        }
        Changed?.Invoke();
    }

    internal Task StartAsync()
    {
        Guid[] ids;
        lock (_gate) ids = Settings.Where(item => item.Enabled).Select(item => item.Id).ToArray();
        return Task.WhenAll(ids.Select(id => RefreshAsync(id)));
    }

    internal Task StopAsync()
    {
        Server[] retired;
        lock (_gate)
        {
            _stopped = true;
            retired = _servers.Values.ToArray();
            _servers.Clear();
        }
        return Task.WhenAll(retired.Select(RetireAsync).Append(_testLifetime.CancelAsync()));
    }

    internal async Task RefreshAsync(Guid id, CancellationToken ct = default)
    {
        Server server;
        McpServerSettings settings;
        lock (_gate)
        {
            if (_stopped || Settings.SingleOrDefault(item => item.Id == id && item.Enabled) is not { } current) return;
            settings = current;
            if (!_servers.TryGetValue(id, out server!)) _servers.Add(id, server = new Server());
        }
        await server.Serial.WaitAsync(ct).ConfigureAwait(false);
        using var deadline = Deadline(settings, server, ct);
        try
        {
            if (server.Stop.IsCancellationRequested) return;
            SetState(id, server, McpStatus.Connecting);
            if (server.Connection is { IsAlive: false }) await CloseAsync(server).ConfigureAwait(false);
            server.Connection ??= new McpConnection(settings, _createHttp, BearerToken(settings));
            if (server.Connection.Capabilities.ValueKind == JsonValueKind.Undefined)
                await server.Connection.InitializeAsync(deadline.Token).ConfigureAwait(false);
            var caps = server.Connection.Capabilities;
            var tools = await DiscoverToolsAsync(server.Connection, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!IsCurrent(id, server)) return;
                server.Tools = tools;
                server.Version = server.Connection.ServerVersion;
                server.HasResources = caps.TryGetProperty("resources", out _);
            }
            SetState(id, server, McpStatus.Connected);
        }
        catch (Exception ex) when (IsConnectionError(ex) || ex is McpDependencyException or McpRpcException)
        {
            await FailAsync(id, server, deadline.IsCancellationRequested ? new OperationCanceledException() : ex).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        finally { server.Serial.Release(); }
    }

    private static async Task<Dictionary<string, McpToolInfo>> DiscoverToolsAsync(McpConnection connection, CancellationToken ct)
        => connection.Capabilities.TryGetProperty("tools", out _)
            ? (await PagesAsync(connection, "tools/list", "tools", ct).ConfigureAwait(false))
                .Select(ParseTool).OfType<McpToolInfo>().DistinctBy(tool => tool.Name, StringComparer.Ordinal)
                .ToDictionary(tool => tool.Name, StringComparer.Ordinal)
            : [];

    internal IReadOnlyList<AssistantToolRegistration> Tools()
    {
        lock (_gate)
        {
            var tools = new List<AssistantToolRegistration>();
            var hasResources = false;
            foreach (var settings in Settings.Where(item => item.Enabled))
            {
                if (!_servers.TryGetValue(settings.Id, out var server) || server.Status != McpStatus.Connected ||
                    server.Connection is not { IsAlive: true }) continue;
                hasResources |= server.HasResources && settings.AllowResources;
                foreach (var tool in server.Tools.Values.Where(tool => IsApproved(settings, tool)))
                {
                    var definition = new AssistantToolDefinition(ToolName(settings.Id, tool.Name),
                        $"MCP {settings.Name} · {tool.Name}\n{tool.Description}", tool.Schema);
                    tools.Add(new(definition, (call, ct) => ModelResultAsync(() => CallToolAsync(settings.Id, server, tool, call.Arguments, ct))));
                }
            }
            if (hasResources)
            {
                tools.Add(new(new("mcp_list_resources", "列出已启用 MCP 服务提供的可读资料与对应服务 ID。",
                    JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false })),
                    (_, ct) => ModelResultAsync(() => ResourcesAsync(ct))));
                tools.Add(new(new("mcp_read_resource", "用 mcp_list_resources 返回的服务 ID 和 URI 读取 MCP 文本资料。",
                    JsonSerializer.SerializeToElement(new { type = "object", properties = new { server_id = new { type = "string" }, uri = new { type = "string" } },
                        required = new[] { "server_id", "uri" }, additionalProperties = false })),
                    (call, ct) => ModelResultAsync(() => ReadResourceAsync(call, ct))));
            }
            return tools;
        }
    }

    private static async Task<string> ModelResultAsync(Func<Task<string>> operation)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or McpRpcException or JsonException)
        {
            return JsonSerializer.Serialize(new { status = "error", message = ex is JsonException ? "MCP 参数格式无效。" : ex.Message }, AgentWireMessage.Json);
        }
    }

    private Task<string> CallToolAsync(Guid id, Server server, McpToolInfo tool, string arguments, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(arguments);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("MCP 工具参数必须是 JSON 对象。");
        var args = json.RootElement.Clone();
        return UseAsync(id, server, settings => server.Tools.TryGetValue(tool.Name, out var current) &&
            current.Fingerprint == tool.Fingerprint && IsApproved(settings, current), async (connection, token) =>
        {
            var result = await connection.RequestAsync("tools/call", new { name = tool.Name, arguments = args }, token).ConfigureAwait(false);
            var text = FormatContent(result, "content");
            return result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True
                ? JsonSerializer.Serialize(new { status = "error", message = text }, AgentWireMessage.Json)
                : text;
        }, ct);
    }

    private async Task<string> ResourcesAsync(CancellationToken ct)
    {
        (Guid Id, string Name, Server Server)[] sources;
        lock (_gate) sources = Settings.Where(item => item.Enabled && item.AllowResources &&
                _servers.TryGetValue(item.Id, out var server) && server.Status == McpStatus.Connected && server.HasResources)
            .Select(item => (item.Id, item.Name, _servers[item.Id])).ToArray();
        var results = await Task.WhenAll(sources.Select(async source =>
        {
            try
            {
                var items = await UseAsync(source.Id, source.Server, settings => settings.AllowResources && source.Server.HasResources,
                    (connection, token) => ListResourcesAsync(source.Server, connection, token), ct).ConfigureAwait(false);
                return new { server_id = source.Id, server = source.Name, resources = items, error = (string?)null };
            }
            catch (Exception ex) when (ex is InvalidOperationException or McpRpcException)
            { return new { server_id = source.Id, server = source.Name, resources = Array.Empty<ResourceInfo>(), error = (string?)ex.Message }; }
        })).ConfigureAwait(false);
        var bounded = new List<object>();
        var count = 2;
        foreach (var result in results)
        {
            foreach (var item in result.resources.Cast<ResourceInfo?>().DefaultIfEmpty(null))
            {
                var entry = new { result.server_id, result.server, resource = item, result.error };
                count += JsonSerializer.Serialize(entry).Length + 1;
                if (count > MaxToolCharacters) return JsonSerializer.Serialize(new { resources = bounded, truncated = true });
                bounded.Add(entry);
            }
        }
        return JsonSerializer.Serialize(new { resources = bounded, truncated = false });
    }

    private async Task<ResourceInfo[]> ListResourcesAsync(Server server, McpConnection connection, CancellationToken ct)
    {
        var items = (await PagesAsync(connection, "resources/list", "resources", ct).ConfigureAwait(false))
            .Select(item => new ResourceInfo(McpConnection.String(item, "uri") ?? "", Limit(McpConnection.String(item, "name") ?? "", 160),
                Limit(McpConnection.String(item, "description") ?? "", 280), McpConnection.String(item, "mimeType")))
            .Where(item => item.uri.Length is > 0 and <= 1024).DistinctBy(item => item.uri).ToArray();
        lock (_gate) server.ResourceUris = items.Select(item => item.uri).ToHashSet(StringComparer.Ordinal);
        return items;
    }

    private async Task<string> ReadResourceAsync(AssistantToolCall call, CancellationToken ct)
    {
        using var args = JsonDocument.Parse(call.Arguments);
        if (!Guid.TryParse(McpConnection.String(args.RootElement, "server_id"), out var id) ||
            McpConnection.String(args.RootElement, "uri") is not { } uri)
            throw new InvalidOperationException("请提供资料列表返回的服务 ID 和 URI。");
        Server server;
        lock (_gate)
        {
            if (!_servers.TryGetValue(id, out server!)) throw new InvalidOperationException("MCP 服务当前不可用。");
        }
        return await UseAsync(id, server, settings => settings.AllowResources && server.HasResources && server.ResourceUris.Contains(uri),
            async (connection, token) => FormatContent(await connection.RequestAsync("resources/read", new { uri }, token).ConfigureAwait(false),
                "contents"), ct).ConfigureAwait(false);
    }

    private async Task<T> UseAsync<T>(Guid id, Server server, Func<McpServerSettings, bool> allowed,
        Func<McpConnection, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        McpServerSettings settings;
        lock (_gate) settings = RequireAllowed();
        using var deadline = Deadline(settings, server, ct);
        try { await server.Serial.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("MCP 服务已停用，或等待执行超时。"); }
        try
        {
            Task<T> pending;
            lock (_gate)
            {
                RequireAllowed();
                ct.ThrowIfCancellationRequested();
                pending = action(server.Connection!, deadline.Token);
            }
            var result = await pending.ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            lock (_gate) RequireAllowed();
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            var failure = deadline.IsCancellationRequested ? new OperationCanceledException() : ex;
            await FailAsync(id, server, failure).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(server.Stop.IsCancellationRequested ? "MCP 服务已停用。" : ErrorMessage(failure));
        }
        finally { server.Serial.Release(); }

        McpServerSettings RequireAllowed()
        {
            var current = Settings.SingleOrDefault(item => item.Id == id && item.Enabled);
            if (current == null || !IsCurrent(id, server) || server.Status != McpStatus.Connected || !allowed(current))
                throw new InvalidOperationException("这项 MCP 能力当前未启用或已变更，请检查设置后重试。");
            return current;
        }
    }

    private static async Task<List<JsonElement>> PagesAsync(McpConnection connection, string method, string property, CancellationToken ct)
    {
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<JsonElement>();
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await connection.RequestAsync(method, cursor == null ? new { } : new { cursor }, ct).ConfigureAwait(false);
            if (!response.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("MCP 服务返回了无效的能力列表。");
            items.AddRange(array.EnumerateArray().Take(200 - items.Count));
            cursor = McpConnection.String(response, "nextCursor");
            if (cursor == null || items.Count >= 200) return items;
            if (cursor.Length > 4096 || !seen.Add(cursor)) throw new InvalidDataException("MCP 服务返回了无效的分页游标。");
        }
        return items;
    }

    private static McpToolInfo? ParseTool(JsonElement value)
    {
        var name = McpConnection.String(value, "name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl) ||
            !value.TryGetProperty("inputSchema", out var schema) || McpConnection.String(schema, "type") != "object" ||
            schema.GetRawText().Length > 12_000) return null;
        var description = Limit(McpConnection.String(value, "description") ?? "", 1200);
        var readOnly = value.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Object &&
            annotations.TryGetProperty("readOnlyHint", out var hint) && hint.ValueKind == JsonValueKind.True;
        var fingerprint = ToolFingerprint(value);
        return new(name, description, schema.Clone(), readOnly, fingerprint);
    }

    private static string ToolFingerprint(JsonElement definition)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in definition.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                if (property.Name == "_meta") continue;
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan)).ToLowerInvariant();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default: element.WriteTo(writer); break;
        }
    }

    private static string FormatContent(JsonElement result, string property)
    {
        var parts = new List<string>();
        if (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True) parts.Add("MCP 工具报告执行失败。");
        if (result.TryGetProperty(property, out var content) && content.ValueKind == JsonValueKind.Array)
            foreach (var item in content.EnumerateArray())
                parts.Add(McpConnection.String(item, "text") ??
                    (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("resource", out var resource)
                        ? McpConnection.String(resource, "text") : null) ?? "[MCP 返回了非文本内容]");
        if (result.TryGetProperty("structuredContent", out var structured)) parts.Add(structured.GetRawText());
        return parts.Count == 0 ? "MCP 服务未返回文本。" : Limit(string.Join('\n', parts), MaxToolCharacters);
    }

    private static string ToolName(Guid id, string name)
    {
        var slug = new string(name.Take(31).Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        return $"mcp_{slug}_{Hash($"{id:N}/{name}")[..20]}";
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Limit(string text, int max) => text.Length <= max ? text : text[..max] + "…";
    internal static bool IsApproved(McpServerSettings settings, McpToolInfo tool) =>
        settings.EnabledTools.TryGetValue(tool.Name, out var fingerprint) && fingerprint == tool.Fingerprint;

    private bool IsCurrent(Guid id, Server server) => _servers.TryGetValue(id, out var current) && ReferenceEquals(current, server);

    private static CancellationTokenSource Deadline(McpServerSettings settings, Server server, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, server.Stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return deadline;
    }

    private void SetState(Guid id, Server server, McpStatus status, string? message = null)
    {
        lock (_gate)
        {
            if (!IsCurrent(id, server)) return;
            server.Status = status;
            server.Message = message;
            if (status != McpStatus.Connected) server.ResourceUris.Clear();
        }
        Changed?.Invoke();
    }

    private async Task FailAsync(Guid id, Server server, Exception ex)
    {
        SetState(id, server, ex is McpDependencyException ? McpStatus.MissingDependency : McpStatus.Error, ErrorMessage(ex));
        await CloseAsync(server).ConfigureAwait(false);
    }

    private static bool IsConnectionError(Exception ex) => ex is IOException or InvalidDataException or HttpRequestException or
        OperationCanceledException or JsonException or KeyNotFoundException or DecoderFallbackException or FormatException;

    private static string ErrorMessage(Exception ex) => ex switch
    {
        OperationCanceledException => "MCP 请求超时或已取消。请重新连接后重试查询。",
        HttpRequestException { StatusCode: null } => "无法连接 MCP 地址，请检查网络和服务状态。",
        HttpRequestException or McpDependencyException or McpRpcException or InvalidDataException => ex.Message,
        _ => "MCP 连接中断或返回无效响应，请检查服务后重新连接。"
    };

    private static async Task RetireAsync(Server? server)
    {
        if (server == null) return;
        await server.Stop.CancelAsync().ConfigureAwait(false);
        await server.Serial.WaitAsync().ConfigureAwait(false);
        try { await CloseAsync(server).ConfigureAwait(false); }
        finally { server.Serial.Release(); }
    }

    private static async Task CloseAsync(Server server)
    {
        if (server.Connection == null) return;
        var connection = server.Connection;
        server.Connection = null;
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    internal static McpServerSettings Normalize(McpServerSettings settings)
    {
        var name = (settings.Name ?? "").Trim();
        var address = (settings.Address ?? "").Trim();
        var environment = (settings.BearerEnvironment ?? "").Trim();
        if (settings.Id == Guid.Empty || name.Length is 0 or > 80 || name.Any(char.IsControl))
            throw new InvalidOperationException("请输入 1 至 80 个字符的服务名称。");
        if (settings.TimeoutSeconds is < 1 or > 180) throw new InvalidOperationException("超时必须在 1 到 180 秒之间。");
        if (settings.Transport == McpTransport.Stdio)
        {
            if (!Path.IsPathFullyQualified(address) || address.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                throw new InvalidOperationException("请输入本地 MCP 可执行程序的绝对路径。");
            address = Path.GetFullPath(address);
            environment = "";
        }
        else if (settings.Transport == McpTransport.StreamableHttp)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) ||
                !(endpoint.Scheme == Uri.UriSchemeHttps || endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback) ||
                endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
                throw new InvalidOperationException("请输入 HTTPS 地址或本机回环 HTTP 地址，通过 Token 对话框配置凭据。");
            if (environment.Length > 128 || environment.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_'))
                throw new InvalidOperationException("Bearer 环境变量名只接受英文字母、数字和下划线。");
            address = endpoint.AbsoluteUri;
        }
        else throw new InvalidOperationException("未知的 MCP 连接方式。");
        return settings with { Name = name, Address = address, BearerEnvironment = environment,
            UseLocalToken = settings.Transport == McpTransport.StreamableHttp && settings.UseLocalToken,
            Arguments = settings.Transport == McpTransport.Stdio ? (settings.Arguments ?? []).ToArray() : [],
            EnabledTools = settings.EnabledTools ?? [] };
    }

    private string PluginDirectory => configDirectory() ?? throw new InvalidOperationException("插件配置目录尚未就绪。");
    private string McpDirectory => Path.GetFullPath(Path.Combine(PluginDirectory, "mcp"));
    internal string ConfigurationFile => Path.Combine(McpDirectory, "servers.json");
    internal string PackageDirectory(Guid id) => Path.Combine(McpDirectory, "packages", id.ToString("N"));

    private List<McpServerSettings> Settings
    {
        get
        {
            if (_settings != null) return _settings;
            try
            {
                string text;
                var migrate = false;
                try { text = File.ReadAllText(ConfigurationFile); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    text = File.ReadAllText(Path.Combine(PluginDirectory, "assistant-mcp.json"));
                    migrate = true;
                }
                var saved = JsonSerializer.Deserialize<McpServerSettings[]>(text, Json) ?? [];
                _settings = saved.Select(item => Normalize(item ?? throw new InvalidDataException()))
                    .DistinctBy(item => item.Id).Take(20).ToList();
                if (migrate) Persist(_settings);
            }
            catch (Exception ex) when (_settings == null && ex is (FileNotFoundException or DirectoryNotFoundException)) { _settings = []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or InvalidDataException)
            {
                _configurationError = "无法读取或迁移 MCP 配置，请检查 AIIsland 配置目录的文件格式和访问权限。";
                _settings ??= [];
            }
            return _settings;
        }
    }

    private void Persist(List<McpServerSettings> settings)
    {
        if (_configurationError != null) throw new InvalidOperationException(_configurationError);
        var path = ConfigurationFile;
        AssistantExtensionFiles.EnsureDirectory(McpDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
            File.Move(temp, path, overwrite: true);
            _settings = settings;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private sealed record ResourceInfo(string uri, string name, string description, string? mime_type);

    private sealed class Server
    {
        internal SemaphoreSlim Serial { get; } = new(1);
        internal CancellationTokenSource Stop { get; } = new();
        internal McpConnection? Connection { get; set; }
        internal McpStatus Status { get; set; } = McpStatus.Connecting;
        internal string? Message { get; set; }
        internal string? Version { get; set; }
        internal bool HasResources { get; set; }
        internal Dictionary<string, McpToolInfo> Tools { get; set; } = [];
        internal HashSet<string> ResourceUris { get; set; } = new(StringComparer.Ordinal);
    }
}
