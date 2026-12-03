using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// <c>Stopped</c>: it was running and has ended (a stdio server exited); the next call to one of its tools starts it again.
/// <c>Disconnected</c>: the user took it down; it stays down until reconnected, and its tools stay offered.
/// </summary>
public enum McpServerState
{
    NotStarted,
    Connecting,
    Connected,
    Failed,
    Stopped,
    Disconnected
}

/// <summary>Answers an MCP server's elicitation (a form for the user).</summary>
public interface IElicitationHandler
{
    ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken);
}

/// <summary>
/// A session's MCP servers. A server is connected the first time an agent that lists its tools runs, and stays
/// connected for the session; stdio servers are children of this process and so live in the session's job.
/// Tools are named <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>. The tools a server reported last are kept in the cache folder,
/// so they stay offered while it is down: what an agent offers never depends on whether a server is up.
/// </summary>
public sealed partial class McpServers : IAsyncDisposable
{
    /// <summary>The start of every MCP tool's name: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    public const string ToolPrefix = "mcp__";

    /// <summary>How long a server may take to start and list its tools, whatever its calls are allowed to take.</summary>
    public const int ConnectTimeoutMs = 60_000;

    /// <summary>In a stdio server's <c>args</c> and <c>env</c>: the session's working folder.</summary>
    public const string FolderTag = "{kc:folder}";

    /// <summary>In a stdio server's <c>args</c> and <c>env</c>: the session's scratchpad.</summary>
    public const string ScratchpadTag = "{kc:scratchpad}";

    private const int MaxToolNameLength = 64;

    private static readonly JsonSerializerOptions CacheJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Func<string> workingFolder;
    private readonly IElicitationHandler elicitation;
    private readonly FileLog log;
    private readonly string? cacheDir;
    private readonly string? scratchpad;

    /// <summary>One connect at a time, so two callers can't start the same server twice.</summary>
    private readonly SemaphoreSlim _connecting = new(1, 1);

    /// <summary>Replaced whole on every change, so a reader on another thread always sees a complete set.</summary>
    private volatile Dictionary<string, Server> _servers = [];

    private volatile bool _disposed;

    /// <param name="cacheDir">Where each server's last reported tool list is kept (<c>cache\mcp</c>); null keeps none.</param>
    /// <param name="scratchpad">The session's scratchpad, for <see cref="ScratchpadTag"/>; null when the session has none.</param>
    public McpServers(McpConfig config, Func<string> workingFolder, IElicitationHandler elicitation, FileLog log, string? cacheDir = null, string? scratchpad = null)
    {
        this.workingFolder = workingFolder;
        this.elicitation = elicitation;
        this.log = log;
        this.cacheDir = cacheDir;
        this.scratchpad = scratchpad;
        foreach (var (name, server) in config.Servers)
        {
            Add(new Server(name, server));
        }
    }

    public McpServers(McpConfig config, string workingFolder, IElicitationHandler elicitation, FileLog log, string? cacheDir = null)
        : this(config, () => workingFolder, elicitation, log, cacheDir)
    {
    }

    /// <summary>Where the session's notices go: a server whose tool definitions changed.</summary>
    public Action<string>? Notice { get; set; }

    /// <summary>Called when what the servers offer or their state changed: a connection, a drop, a removal, new tool definitions. May be called on any thread.</summary>
    public Action? Changed { get; set; }

    /// <summary>
    /// The tools of every server, whatever its state: a server that is down offers the tools it reported last (live or cached), and a
    /// call finds out what it can do. Only a server that has never reported any tools offers none.
    /// </summary>
    public IEnumerable<ITool> Tools => _servers.Values.SelectMany(s => s.Tools.Values);

    /// <summary>Tests connect a server in-process instead of starting it.</summary>
    internal Func<string, IClientTransport>? TransportFactory { get; set; }

    /// <summary>The start of a server's tool names: <c>mcp__&lt;alias&gt;__</c>.</summary>
    public static string ToolNamePrefix(string server) => $"{ToolPrefix}{Sanitized(server)}__";

    public IReadOnlyList<McpServerStatus> Status() =>
        [
            .. _servers.Values.Select(s => s.HasExited ? new McpServerStatus(s.Name, s.Config.Type, McpServerState.Stopped, s.Tools.Count, s.Error ?? "the server process has exited; it starts again on the next call to one of its tools", s.ToolsFromCache) : new McpServerStatus(s.Name, s.Config.Type, s.State, s.Tools.Count, s.Error, s.ToolsFromCache))
        ];

    /// <summary>The tools this session refuses for a server (its <c>disabledTools</c> as last applied); empty for an unknown server.</summary>
    public IReadOnlyList<string> DisabledTools(string name) => _servers.TryGetValue(name, out var server) ? server.Config.DisabledTools : [];

    /// <summary>The tools a server reported (live, else cached), in its own order and with its own names; empty for an unknown server.</summary>
    public IReadOnlyList<McpReportedTool> ReportedTools(string name) =>
        _servers.TryGetValue(name, out var server) ? [.. server.Tools.Values.Select(t => t.Reported)] : [];

    /// <summary>The <c>mcp__</c> names of a server's tools (live, else cached), in its own order; empty for an unknown server.</summary>
    public IReadOnlyList<string> ToolNames(string name) =>
        _servers.TryGetValue(name, out var server) ? [.. server.Tools.Keys] : [];

    /// <summary>Connects the servers whose tools the agent's <c>tools</c> map could match. Failures are recorded, not thrown.</summary>
    public async Task EnsureConnectedAsync(AgentConfig agent, Action<string> notice, CancellationToken cancellationToken)
    {
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            foreach (var server in _servers.Values.Where(s => s.State == McpServerState.NotStarted && Wanted(agent, s.Alias)))
            {
                server.EnvRemove = agent.EnvRemove;
                await ConnectAsync(server, cancellationToken);
                if (server.State == McpServerState.Failed)
                {
                    notice($"MCP server {server.Name} failed to start: {server.Error}");
                }
            }
        }
        finally
        {
            _connecting.Release();
        }
    }

    public async Task<McpServerStatus> ReconnectAsync(string name, AgentConfig agent, CancellationToken cancellationToken)
    {
        var server = Named(name);
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            server.EnvRemove = agent.EnvRemove;
            await server.DisposeClientAsync();
            await ConnectAsync(server, cancellationToken);
        }
        finally
        {
            _connecting.Release();
        }
        return Status().Single(st => st.Name == name);
    }

    /// <summary>Takes a server down for this session: its client goes, its tools stay offered, and a call to one is refused until it is reconnected.</summary>
    public async Task DisconnectAsync(string name, CancellationToken cancellationToken)
    {
        var server = Named(name);
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            await server.DisposeClientAsync();
            server.State = McpServerState.Disconnected;
            server.Error = null;
            log.Write($"mcp {server.Name}: disconnected by the user");
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>
    /// Brings the servers in line with a changed <c>mcp.json</c>: a new server is added, not started; a removed one is closed and its tools
    /// go; a server whose connection settings changed is connected again if it was up or had failed. A change to <c>disabledTools</c> alone
    /// touches no connection and applies at once, without waiting for a connect in progress; cancelling the wait for the rest leaves it applied.
    /// </summary>
    public async Task ApplyAsync(McpConfig config, CancellationToken cancellationToken)
    {
        foreach (var (name, settings) in config.Servers)
            if (_servers.TryGetValue(name, out var same) && ConnectionOf(same.Config) == ConnectionOf(settings))
            {
                same.Config = settings;
            }

        if (!NeedsConnecting(config))
        {
            return;
        }

        await _connecting.WaitAsync(cancellationToken);
        try
        {
            foreach (var gone in _servers.Values.Where(s => !config.Servers.ContainsKey(s.Name)).ToList())
            {
                _servers = _servers.Where(s => s.Key != gone.Name).ToDictionary();
                await gone.DisposeClientAsync();
                log.Write($"mcp {gone.Name}: removed");
                Changed?.Invoke();
            }
            foreach (var (name, settings) in config.Servers)
            {
                if (!_servers.TryGetValue(name, out var server))
                {
                    Add(new Server(name, settings));
                    continue;
                }
                bool reconnect = ConnectionOf(server.Config) != ConnectionOf(settings) && server.State is not (McpServerState.NotStarted or McpServerState.Disconnected);
                server.Config = settings;
                if (!reconnect)
                {
                    continue;
                }

                await server.DisposeClientAsync();
                await ConnectAsync(server, cancellationToken);
            }
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>
    /// After the working folder changed: a connected server started with <see cref="FolderTag"/> still has the old folder, so it is
    /// connected again. A server that is not up gets the new folder when it next starts.
    /// </summary>
    public async Task FolderChangedAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        await _connecting.WaitAsync(cancellationToken);
        try
        {
            foreach (var server in _servers.Values.Where(s => s.State == McpServerState.Connected && UsesFolder(s.Config)))
            {
                await server.DisposeClientAsync();
                await ConnectAsync(server, cancellationToken);
                log.Write($"mcp {server.Name}: connected again for the new working folder");
            }
        }
        finally
        {
            _connecting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        // Callers block on this from the UI thread (closing a session), so no await may resume on a captured context.
        foreach (var server in _servers.Values)
        {
            await server.DisposeClientAsync().ConfigureAwait(false);
        }

        // A connect still in progress releases the semaphore when it ends, so only a free one is disposed.
        if (_connecting.Wait(0))
        {
            _connecting.Dispose();
        }
    }

    /// <summary>A hash of the tools in canonical form: sorted by name, with every object's keys sorted. Array order is meaning, so it stays.</summary>
    internal static string DefinitionHash(IEnumerable<McpReportedTool> tools)
    {
        var canonical = new JsonArray([
            .. tools.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Description,
            ["inputSchema"] = Canonical(JsonSerializer.SerializeToNode(t.InputSchema)),
        })
        ]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString())));
    }

    /// <summary>Where a server's last reported tools are kept: <c>&lt;alias&gt;.json</c> in the cache folder.</summary>
    internal static string CacheFile(string cacheDir, string server) => Path.Combine(cacheDir, Sanitized(server) + ".json");

    internal static string Sanitized(string text) => UnsafeNameCharacters().Replace(text, "_");

    /// <summary>Fills in <see cref="FolderTag"/> and <see cref="ScratchpadTag"/>; a scratchpad tag in a session without one is an error.</summary>
    internal static string ExpandSessionTags(string text, string folder, string? scratchpad)
    {
        if (text.Contains(ScratchpadTag, StringComparison.Ordinal) && scratchpad is null)
        {
            throw new InvalidOperationException($"{ScratchpadTag} is used, but this session has no scratchpad.");
        }

        return text.Replace(FolderTag, folder, StringComparison.Ordinal).Replace(ScratchpadTag, scratchpad, StringComparison.Ordinal);
    }

    /// <summary>Whether a <c>tools</c> key naming an MCP tool uses only characters a tool name can hold (wildcards allowed); the names the model sees are sanitised, so a key with other characters never matches.</summary>
    internal static bool IsMatchableKey(string key) => !UnsafeKeyCharacters().IsMatch(key);

    private static bool UsesFolder(McpServerConfig settings) =>
        settings.Args.Concat(settings.Env.Values).Any(value => value.Contains(FolderTag, StringComparison.Ordinal));

    private static string Offline(string tool, Server server) => $"{tool} is offline: the user disconnected the {server.Name} server.";

    /// <summary>A server's settings without <c>disabledTools</c>, which needs no new connection.</summary>
    private static string ConnectionOf(McpServerConfig settings)
    {
        var node = (JsonObject)JsonSerializer.SerializeToNode(settings, ConfigLoader.JsonOptions)!;
        node.Remove("disabledTools");
        return node.ToJsonString();
    }

    /// <summary>
    /// A server is wanted when the agent offers some of its tools, or a command wraps one of them (the tool itself may be <c>deny</c>),
    /// unless the agent has the server <c>off</c>.
    /// </summary>
    private static bool Wanted(AgentConfig agent, string server) =>
        !(agent.Tools.TryGetValue(ToolNamePrefix(server) + "*", out var whole) && whole == Permission.Off)
        && (agent.Tools.Where(t => t.Value is not (Permission.Deny or Permission.Off)).Any(t => KeyCouldMatchServer(t.Key, server))
            || agent.Commands.Values.Any(c => c.Tool.StartsWith(ToolNamePrefix(server), StringComparison.Ordinal)));

    /// <summary>Whether a tools key can match a tool of <paramref name="server"/>: the server segment of <c>mcp__server__tool</c> may itself be a wildcard, as in <c>mcp__*__get_*</c>.</summary>
    private static bool KeyCouldMatchServer(string key, string server)
    {
        const string Prefix = ToolPrefix;
        if (key.StartsWith(ToolNamePrefix(server), StringComparison.Ordinal))
        {
            return true;
        }

        if (!key.Contains('*'))
        {
            return false;
        }

        // A key that names no server could still match any of this server's tools: it can if what it fixes before its first * is not at odds with "mcp__server__".
        if (!key.StartsWith(Prefix, StringComparison.Ordinal))
        {
            string fixedStart = key[..key.IndexOf('*')], candidate = ToolNamePrefix(server);
            return candidate.StartsWith(fixedStart, StringComparison.Ordinal);
        }
        string rest = key[Prefix.Length..];
        int end = rest.IndexOf("__", StringComparison.Ordinal);
        return PermissionRules.Wildcard(end < 0 ? rest : rest[..end]).IsMatch(server);
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Canonical)]),
        _ => node?.DeepClone(),
    };

    private static string UniqueName(string name, HashSet<string> taken, Dictionary<string, McpTool> named)
    {
        if (name.Length > MaxToolNameLength)
        {
            name = name[..MaxToolNameLength];
        }

        string candidate = name;
        for (int n = 2; taken.Contains(candidate) || named.ContainsKey(candidate); n++)
        {
            string suffix = $"_{n}";
            candidate = name[..Math.Min(name.Length, MaxToolNameLength - suffix.Length)] + suffix;
        }
        return candidate;
    }

    [System.Text.RegularExpressions.GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial System.Text.RegularExpressions.Regex UnsafeNameCharacters();

    [System.Text.RegularExpressions.GeneratedRegex("[^A-Za-z0-9_*?-]")]
    private static partial System.Text.RegularExpressions.Regex UnsafeKeyCharacters();

    /// <summary>
    /// Starts or reconnects a server that is down, for a call that found it so, once: callers that wait on the same lock find it
    /// up and don't start it again. Null on success, else why not. A failure leaves the server <see cref="McpServerState.Stopped"/>
    /// with its tools offered, so the next call tries again. <paramref name="stale"/> is the client a failed call used: if another
    /// caller has replaced it since, there is nothing left to do. A server the user disconnected or removed meanwhile is not started.
    /// </summary>
    private async Task<string?> RestartAsync(Server server, string tool, CancellationToken cancellationToken, McpClient? stale = null)
    {
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            if (server.State == McpServerState.Disconnected)
            {
                return Offline(tool, server);
            }

            if (!_servers.TryGetValue(server.Name, out var current) || current != server)
            {
                return $"{tool} is gone: the MCP server {server.Name} was removed.";
            }

            if (server.State == McpServerState.Connected && !server.HasExited && server.Client is not null && !ReferenceEquals(server.Client, stale))
            {
                return null;
            }

            await server.DisposeClientAsync();
            try
            {
                await ConnectAsync(server, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                server.State = McpServerState.Stopped;
                throw;
            }
            if (server.State == McpServerState.Connected)
            {
                log.Write($"mcp {server.Name}: started again for a call");
                return null;
            }
            string why = $"MCP server {server.Name} could not be started again: {server.Error}";
            server.State = McpServerState.Stopped;
            server.Error = why;
            return why;
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>Marks a server whose process ended during a call, so the next call starts it again.</summary>
    private void MarkStopped(Server server, string why)
    {
        server.State = McpServerState.Stopped;
        server.Error = why;
        log.Write($"mcp {server.Name}: {why}");
    }

    private Server Named(string name) => _servers.TryGetValue(name, out var s) ? s : throw new ArgumentException($"No MCP server named {name}.");

    /// <summary>Whether bringing the servers in line with <paramref name="config"/> adds, removes or reconfigures one, which waits for the connect lock.</summary>
    private bool NeedsConnecting(McpConfig config) =>
        _servers.Keys.Any(name => !config.Servers.ContainsKey(name))
        || config.Servers.Any(s => !_servers.TryGetValue(s.Key, out var server) || ConnectionOf(server.Config) != ConnectionOf(s.Value));

    private void Add(Server server)
    {
        server.Changed = () => Changed?.Invoke();
        _servers = new Dictionary<string, Server>(_servers) { [server.Name] = server };
        LoadCache(server);
        Changed?.Invoke();
    }

    private async Task ConnectAsync(Server server, CancellationToken cancellationToken)
    {
        server.State = McpServerState.Connecting;
        server.Error = null;
        try
        {
            var options = new McpClientOptions
            {
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = (request, ct) => elicitation.ElicitAsync(server.Name, request!, ct),
                },
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(server.Config.TimeoutMs, ConnectTimeoutMs)));
            server.Client = await McpClient.CreateAsync(TransportFactory?.Invoke(server.Name) ?? Transport(server), options, cancellationToken: timeout.Token);
            if (_disposed)
            {
                // The session closed while this server was starting: nobody is left to dispose it.
                await server.DisposeClientAsync();
                server.State = McpServerState.NotStarted;
                return;
            }
            server.Client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, async (_, ct) => await RefreshToolsAsync(server, ct));
            await RefreshToolsAsync(server, timeout.Token);
            server.State = McpServerState.Connected;
            log.Write($"mcp {server.Name}: connected, {server.Tools.Count} tools");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            server.State = McpServerState.Failed;
            server.Error = e is OperationCanceledException ? $"no answer within {server.Config.TimeoutMs} ms" : e.Message;
            log.Write($"mcp {server.Name}: failed", e);
            await server.DisposeClientAsync();
        }
        catch (OperationCanceledException)
        {
            // Cancelled by the user: the next run tries again.
            server.State = McpServerState.NotStarted;
            await server.DisposeClientAsync();
            throw;
        }
    }

    private IClientTransport Transport(Server server)
    {
        var c = server.Config;
        if (c.Type == McpTransport.Http)
        {
            string url = EnvReference.Expand(c.Url!);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint))
            {
                throw new SecretException($"The url of MCP server {server.Name} is not an absolute URL once {{env:…}} is filled in ({c.Url}).");
            }

            var headers = c.Headers.ToDictionary(h => h.Key, h => EnvReference.Expand(h.Value));
            return new HttpClientTransport(
                new HttpClientTransportOptions { Name = server.Name, Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers },
                new HttpClient(new ContentLengthHandler()) { Timeout = Timeout.InfiniteTimeSpan },
                ownsHttpClient: true);
        }

        var env = new Dictionary<string, string?>();
        foreach (var name in server.EnvRemove)
        {
            env[name] = null;
        }

        env[ToolProcess.Variable] = "1";
        string folder = workingFolder();
        foreach (var (name, value) in c.Env)
        {
            env[name] = EnvReference.Expand(ExpandSessionTags(value, folder, scratchpad));
        }
        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server.Name,
            Command = KitsunePaths.Expand(EnvReference.Expand(c.Command!)),
            Arguments = [.. c.Args.Select(a => KitsunePaths.Expand(EnvReference.Expand(ExpandSessionTags(a, folder, scratchpad))))],
            WorkingDirectory = folder,
            EnvironmentVariables = env,
            StandardErrorLines = line => log.Write($"mcp {server.Name} stderr: {line}"),
        });
    }

    /// <summary>Asks a connected server for its tools (on connect, and when it says they changed), adopts them and keeps them in the cache.</summary>
    private async Task RefreshToolsAsync(Server server, CancellationToken cancellationToken)
    {
        if (server.Client is not { } client)
        {
            return;
        }

        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        List<McpReportedTool> reported = [.. tools.Select(t => new McpReportedTool(t.Name, t.Description, t.JsonSchema.Clone()))];
        Adopt(server, reported, fromCache: false);
        WriteCache(server, reported);
    }

    /// <summary>
    /// Takes a server's reported tools on offer. Definitions whose canonical form is unchanged keep the tools already on offer, so the
    /// same bytes go out and the prompt cache holds even when a server reorders its keys; a real change replaces them, with a notice.
    /// </summary>
    private void Adopt(Server server, IReadOnlyList<McpReportedTool> reported, bool fromCache)
    {
        string hash = DefinitionHash(reported);
        if (hash != server.DefinitionHash)
        {
            bool changed = server.DefinitionHash is not null;
            server.Tools = Name(server, reported);
            server.DefinitionHash = hash;
            if (changed)
            {
                Notice?.Invoke($"{server.Name}: tool definitions changed; the prompt cache starts over");
            }

            Changed?.Invoke();
        }
        server.ToolsFromCache = fromCache;
    }

    /// <summary>The names go to the model API, which takes letters, digits, _ and - up to 64 characters; two tools may not end up with one name.</summary>
    private Dictionary<string, McpTool> Name(Server server, IReadOnlyList<McpReportedTool> reported)
    {
        var taken = _servers.Values.Where(s => s != server).SelectMany(s => s.Tools.Keys).ToHashSet();
        var named = new Dictionary<string, McpTool>();
        foreach (var t in reported)
        {
            string name = UniqueName(ToolNamePrefix(server.Name) + Sanitized(t.Name), taken, named);
            named[name] = new McpTool(this, server, t, name);
        }
        return named;
    }

    private void WriteCache(Server server, IReadOnlyList<McpReportedTool> reported)
    {
        if (cacheDir is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(cacheDir);
            AtomicFile.WriteAllText(CacheFile(cacheDir, server.Name), JsonSerializer.Serialize(reported, CacheJson));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"mcp {server.Name}: the tool cache could not be written", e);
        }
    }

    /// <summary>A server that is not up offers the tools it reported last; a cache that can't be read is left alone (the next connect replaces it).</summary>
    private void LoadCache(Server server)
    {
        if (cacheDir is null || !File.Exists(CacheFile(cacheDir, server.Name)))
        {
            return;
        }

        try
        {
            var reported = JsonSerializer.Deserialize<List<McpReportedTool>>(File.ReadAllText(CacheFile(cacheDir, server.Name)), CacheJson);
            if (reported is { Count: > 0 })
            {
                Adopt(server, reported, fromCache: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log.Write($"mcp {server.Name}: the tool cache could not be read", e);
        }
    }

    /// <summary>
    /// Sends request bodies with a Content-Length instead of chunked: the mGBA server can't read chunked requests, and
    /// the SDK then reports "response completed without a reply".
    /// </summary>
    private sealed class ContentLengthHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is { } content)
            {
                await content.LoadIntoBufferAsync(cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Server(string name, McpServerConfig config)
    {
        private McpServerState _state;

        public string Name { get; } = name;

        /// <summary>The name in tool names: <see cref="Name"/> with what a model API does not take replaced by <c>_</c>.</summary>
        public string Alias { get; } = Sanitized(name);

        /// <summary>Replaced when <c>mcp.json</c> changes; <c>disabledTools</c> is read from it at every call.</summary>
        public McpServerConfig Config { get; set; } = config;

        public McpServerState State
        {
            get
            {
                return _state;
            }

            set
            {
                if (_state == value)
                {
                    return;
                }

                _state = value;
                Changed?.Invoke();
            }
        }

        /// <summary>Called when <see cref="State"/> changes; set by the owner.</summary>
        public Action? Changed { get; set; }
        public string? Error { get; set; }
        public McpClient? Client { get; set; }

        /// <summary>The variables the agent that connected this server removes from its environment; a server started again gets the same.</summary>
        public IReadOnlyCollection<string> EnvRemove { get; set; } = [];

        /// <summary>A stdio server whose process has ended. (An http server is only known to be down by a failed call.)</summary>
        public bool HasExited => Config.Type == McpTransport.Stdio && State == McpServerState.Connected && Client is { } c && c.Completion.IsCompleted;

        /// <summary>The tools it reported last, live or cached: kept whatever its state, so what is offered does not depend on it being up.</summary>
        public Dictionary<string, McpTool> Tools { get; set; } = [];

        /// <summary>The canonical hash of <see cref="Tools"/>; null until it has reported any.</summary>
        public string? DefinitionHash { get; set; }
        public bool ToolsFromCache { get; set; }

        public async Task DisposeClientAsync()
        {
            if (Client is { } client)
            {
                Client = null;
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception) { /* a dead server can't be closed cleanly */ }
            }
        }
    }

    /// <summary>One MCP tool. Its result text is the concatenated text content; other content is named in brackets.</summary>
    private sealed class McpTool(McpServers owner, Server server, McpReportedTool tool, string name) : IMaybeUnavailableTool
    {
        public string Name { get; } = name;
        public string Description => tool.Description ?? string.Empty;
        public JsonElement Parameters => tool.InputSchema;
        public McpReportedTool Reported => tool;

        public string? Unavailable =>
            server.Config.DisabledTools.Contains(tool.Name) ? $"{Name} was disabled by the user; don't call it again this session." : server.State == McpServerState.Disconnected ? Offline(Name, server) : null;

        public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            var arguments = input.ValueKind == JsonValueKind.Object
                ? input.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
                : [];

            // A command that wraps this tool reaches it without the tool box's check.
            if (Unavailable is { } refused)
            {
                return ToolResult.Error(refused);
            }

            // A server found down before the call is started again and the call runs on it. A call that is already
            // on its way is never repeated: it may have run.
            string? restarted = null;
            if (server.State != McpServerState.Connected || server.HasExited || server.Client is null)
            {
                if (await owner.RestartAsync(server, Name, cancellationToken) is { } why)
                {
                    return ToolResult.Error(why);
                }

                restarted = $"(MCP server {server.Name} had stopped and was started again for this call.)\n";
            }

            CallToolResult result;
            McpClient? used = null;
            for (int attempt = 1; ; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(server.Config.TimeoutMs));
                try
                {
                    used = server.Client;
                    result = await server.Client!.CallToolAsync(tool.Name, arguments, cancellationToken: timeout.Token);
                    break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return ToolResult.Error($"{Name} gave no answer within {server.Config.TimeoutMs} ms.");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (await EndedTheServerAsync(server))
                    {
                        owner.MarkStopped(server, "the server process exited during a call");
                        return ToolResult.Error($"{Name} ended the MCP server {server.Name} (it exited during the call: {e.Message}). The call was not repeated; the server starts again on the next call.");
                    }

                    // An http server that refuses the connection or has lost the session never saw the call: reconnect and send it once more.
                    if (attempt == 1 && server.Config.Type == McpTransport.Http && NeverReachedTheServer(e))
                    {
                        if (await owner.RestartAsync(server, Name, cancellationToken, used) is { } why)
                        {
                            return ToolResult.Error(why);
                        }

                        restarted = $"(MCP server {server.Name} had lost its connection and was reconnected for this call.)\n";
                        continue;
                    }
                    return ToolResult.Error($"{Name} failed: {e.Message}");
                }
            }
            var (text, images) = McpToolContent.Read(result.Content, context);
            return new ToolResult(restarted + text, result.IsError == true) { Images = images };
        }

        /// <summary>A stdio server whose process ended while a call was on it (the client's completion follows the failed call by a moment).</summary>
        private static async Task<bool> EndedTheServerAsync(Server server) =>
            server.Config.Type == McpTransport.Stdio && server.Client is { } client && await Task.WhenAny(client.Completion, Task.Delay(1000)) == client.Completion;

        /// <summary>Refused connection or an unknown session: the request was never processed, so sending it again can't repeat it.</summary>
        private static bool NeverReachedTheServer(Exception e) =>
            e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound }
            || e.InnerException is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound };
    }
}
