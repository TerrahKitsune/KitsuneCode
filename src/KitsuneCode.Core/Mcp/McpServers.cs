using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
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
/// A session's MCP servers. The tools a server reported last are kept in the cache folder and offered whatever its state, so what an
/// agent offers never depends on whether a server is up. A server is therefore started by the first call to one of its tools; only one
/// that has never reported its tools is connected before the turn of an agent that lists them. Once up it stays connected for the
/// session; stdio servers are children of this process and so live in the session's job.
/// Tools are named <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.
/// </summary>
public sealed class McpServers : IAsyncDisposable
{
    /// <summary>The start of every MCP tool's name: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    public const string ToolPrefix = "mcp__";

    /// <summary>How long a server may take to start and list its tools, whatever its calls are allowed to take.</summary>
    public const int ConnectTimeoutMs = 60_000;

    /// <summary>In a stdio server's <c>args</c> and <c>env</c>: the session's working folder.</summary>
    public const string FolderTag = "{kc:folder}";

    /// <summary>In a stdio server's <c>args</c> and <c>env</c>: the session's scratchpad.</summary>
    public const string ScratchpadTag = "{kc:scratchpad}";

    private readonly Func<string> workingFolder;
    private readonly IElicitationHandler elicitation;
    private readonly FileLog log;
    private readonly McpToolCache cache;
    private readonly string? scratchpad;

    /// <summary>Held while the set of servers or the names of their tools change, never across a wait.</summary>
    private readonly Lock _shared = new();

    /// <summary>Replaced whole on every change, so a reader on another thread always sees a complete set.</summary>
    private volatile Dictionary<string, McpConnection> _servers = [];

    private volatile bool _disposed;

    /// <param name="cacheDir">Where each server's last reported tool list is kept (<c>cache\mcp</c>); null keeps none.</param>
    /// <param name="scratchpad">The session's scratchpad, for <see cref="ScratchpadTag"/>; null when the session has none.</param>
    public McpServers(McpConfig config, Func<string> workingFolder, IElicitationHandler elicitation, FileLog log, string? cacheDir = null, string? scratchpad = null)
    {
        this.workingFolder = workingFolder;
        this.elicitation = elicitation;
        this.log = log;
        this.scratchpad = scratchpad;
        cache = new McpToolCache(cacheDir, log);
        foreach (var (name, server) in config.Servers)
        {
            Add(new McpConnection(name, server));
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
    public static string ToolNamePrefix(string server) => $"{ToolPrefix}{McpToolDefinitions.Sanitized(server)}__";

    public IReadOnlyList<McpServerStatus> Status() => [.. _servers.Values.Select(s => s.Status())];

    /// <summary>The tools this session refuses for a server (its <c>disabledTools</c> as last applied); empty for an unknown server.</summary>
    public IReadOnlyList<string> DisabledTools(string name) => _servers.TryGetValue(name, out var server) ? server.Config.DisabledTools : [];

    /// <summary>The tools a server reported (live, else cached), in its own order and with its own names; empty for an unknown server.</summary>
    public IReadOnlyList<McpReportedTool> ReportedTools(string name) =>
        _servers.TryGetValue(name, out var server) ? [.. server.Tools.Values.Select(t => t.Reported)] : [];

    /// <summary>The <c>mcp__</c> names of a server's tools (live, else cached), in its own order; empty for an unknown server.</summary>
    public IReadOnlyList<string> ToolNames(string name) =>
        _servers.TryGetValue(name, out var server) ? [.. server.Tools.Keys] : [];

    /// <summary>
    /// Gets the servers ready whose tools the agent's <c>tools</c> map could match. One that has never reported its tools is connected
    /// now, side by side with the others like it, because nothing can be offered for it before it has. One whose tools are known is
    /// left for the first call to one of them. Failures are recorded, not thrown.
    /// </summary>
    public async Task EnsureConnectedAsync(AgentConfig agent, Action<string> notice, CancellationToken cancellationToken)
    {
        List<McpConnection> unknown = [];
        foreach (var server in _servers.Values.Where(s => s.State == McpServerState.NotStarted && Wanted(agent, s.Alias)))
        {
            server.EnvRemove = agent.EnvRemove;
            if (server.DefinitionHash is null)
            {
                unknown.Add(server);
            }
        }

        await Task.WhenAll(unknown.Select(server => ConnectUnlessStartedAsync(server, cancellationToken)));

        foreach (var server in unknown.Where(s => s.State == McpServerState.Failed))
        {
            notice($"MCP server {server.Name} failed to start: {server.Error}");
        }
    }

    public async Task<McpServerStatus> ReconnectAsync(string name, AgentConfig agent, CancellationToken cancellationToken)
    {
        var server = Named(name);
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            server.EnvRemove = agent.EnvRemove;
            await server.DisposeClientAsync();
            await ConnectAsync(server, cancellationToken);
        }
        finally
        {
            server.Changing.Release();
        }

        return server.Status();
    }

    /// <summary>Takes a server down for this session: its client goes, its tools stay offered, and a call to one is refused until it is reconnected.</summary>
    public async Task DisconnectAsync(string name, CancellationToken cancellationToken)
    {
        var server = Named(name);
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            await server.DisposeClientAsync();
            server.State = McpServerState.Disconnected;
            server.Error = null;
            log.Write($"mcp {server.Name}: disconnected by the user");
        }
        finally
        {
            server.Changing.Release();
        }
    }

    /// <summary>
    /// Brings the servers in line with a changed <c>mcp.json</c>: a new server is added, not started; a removed one is closed and its tools
    /// go; a server whose connection settings changed is connected again if it was up or had failed. A change to <c>disabledTools</c> alone
    /// touches no connection and applies at once. The rest waits, server by server, for a connect of that server in progress; cancelling
    /// that wait leaves what was applied before it.
    /// </summary>
    public async Task ApplyAsync(McpConfig config, CancellationToken cancellationToken)
    {
        foreach (var (name, settings) in config.Servers)
        {
            if (_servers.TryGetValue(name, out var same) && ConnectionOf(same.Config) == ConnectionOf(settings))
            {
                same.Config = settings;
            }
        }

        foreach (var gone in _servers.Values.Where(s => !config.Servers.ContainsKey(s.Name)).ToList())
        {
            await RemoveAsync(gone, cancellationToken);
        }

        foreach (var (name, settings) in config.Servers)
        {
            if (!_servers.TryGetValue(name, out var server))
            {
                Add(new McpConnection(name, settings));
            }
            else if (ConnectionOf(server.Config) != ConnectionOf(settings))
            {
                await ReconfigureAsync(server, settings, cancellationToken);
            }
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

        var started = _servers.Values.Where(s => s.State == McpServerState.Connected && McpTransports.UsesFolder(s.Config));
        await Task.WhenAll(started.Select(server => ConnectAgainInTheNewFolderAsync(server, cancellationToken)));
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        // Callers block on this from the UI thread (closing a session), so no await may resume on a captured context.
        foreach (var server in _servers.Values)
        {
            await server.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts or reconnects a server that is not up, for a call that found it so, once: callers that wait on the same lock find it
    /// up and don't start it again. Null on success, else why not. A failure leaves the server <see cref="McpServerState.Stopped"/>
    /// with its tools offered, so the next call tries again. <paramref name="stale"/> is the client a failed call used: if another
    /// caller has replaced it since, there is nothing left to do. A server the user disconnected or removed meanwhile is not started.
    /// </summary>
    internal async Task<string?> StartForACallAsync(McpConnection server, string tool, CancellationToken cancellationToken, McpClient? stale = null)
    {
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            if (server.State == McpServerState.Disconnected)
            {
                return server.Offline(tool);
            }

            if (!IsCurrent(server))
            {
                return $"{tool} is gone: the MCP server {server.Name} was removed.";
            }

            if (server.IsUp && !ReferenceEquals(server.Client, stale))
            {
                return null;
            }

            string again = server.State == McpServerState.NotStarted ? string.Empty : " again";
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
                log.Write($"mcp {server.Name}: started{again} for a call");
                return null;
            }

            string why = $"MCP server {server.Name} could not be started{again}: {server.Error}";
            server.State = McpServerState.Stopped;
            server.Error = why;
            return why;
        }
        finally
        {
            server.Changing.Release();
        }
    }

    /// <summary>Marks a server whose process ended during a call, so the next call starts it again.</summary>
    internal void MarkStopped(McpConnection server, string why)
    {
        server.State = McpServerState.Stopped;
        server.Error = why;
        log.Write($"mcp {server.Name}: {why}");
    }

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
    private static bool Wanted(AgentConfig agent, string server)
    {
        if (agent.Tools.TryGetValue(ToolNamePrefix(server) + "*", out var whole) && whole == Permission.Off)
        {
            return false;
        }

        return agent.Tools.Where(t => t.Value is not (Permission.Deny or Permission.Off)).Any(t => KeyCouldMatchServer(t.Key, server))
            || agent.Commands.Values.Any(c => c.Tool.StartsWith(ToolNamePrefix(server), StringComparison.Ordinal));
    }

    /// <summary>Whether a tools key can match a tool of <paramref name="server"/>: the server segment of <c>mcp__server__tool</c> may itself be a wildcard, as in <c>mcp__*__get_*</c>.</summary>
    private static bool KeyCouldMatchServer(string key, string server)
    {
        if (key.StartsWith(ToolNamePrefix(server), StringComparison.Ordinal))
        {
            return true;
        }

        if (!key.Contains('*'))
        {
            return false;
        }

        // A key that names no server could still match any of this server's tools: it can if what it fixes before its first * is not at odds with "mcp__server__".
        if (!key.StartsWith(ToolPrefix, StringComparison.Ordinal))
        {
            string fixedStart = key[..key.IndexOf('*')];
            return ToolNamePrefix(server).StartsWith(fixedStart, StringComparison.Ordinal);
        }

        string rest = key[ToolPrefix.Length..];
        int end = rest.IndexOf("__", StringComparison.Ordinal);
        return PermissionRules.Wildcard(end < 0 ? rest : rest[..end]).IsMatch(server);
    }

    private McpConnection Named(string name) => _servers.TryGetValue(name, out var s) ? s : throw new ArgumentException($"No MCP server named {name}.");

    /// <summary>Whether <paramref name="server"/> is still one of the session's: not removed, and not replaced by another of its name.</summary>
    private bool IsCurrent(McpConnection server) => _servers.TryGetValue(server.Name, out var current) && current == server;

    private void Add(McpConnection server)
    {
        server.Changed = () => Changed?.Invoke();
        lock (_shared)
        {
            _servers = new Dictionary<string, McpConnection>(_servers) { [server.Name] = server };
        }

        if (cache.Read(server.Name) is { } reported)
        {
            Adopt(server, reported, fromCache: true);
        }

        Changed?.Invoke();
    }

    private async Task RemoveAsync(McpConnection gone, CancellationToken cancellationToken)
    {
        await gone.Changing.WaitAsync(cancellationToken);
        try
        {
            lock (_shared)
            {
                _servers = _servers.Where(s => s.Key != gone.Name).ToDictionary();
            }

            await gone.DisposeClientAsync();
            log.Write($"mcp {gone.Name}: removed");
        }
        finally
        {
            gone.Changing.Release();
        }

        Changed?.Invoke();
    }

    private async Task ReconfigureAsync(McpConnection server, McpServerConfig settings, CancellationToken cancellationToken)
    {
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            bool reconnect = server.State is not (McpServerState.NotStarted or McpServerState.Disconnected);
            server.Config = settings;
            if (reconnect)
            {
                await server.DisposeClientAsync();
                await ConnectAsync(server, cancellationToken);
            }
        }
        finally
        {
            server.Changing.Release();
        }
    }

    private async Task ConnectUnlessStartedAsync(McpConnection server, CancellationToken cancellationToken)
    {
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            if (server.State == McpServerState.NotStarted && IsCurrent(server))
            {
                await ConnectAsync(server, cancellationToken);
            }
        }
        finally
        {
            server.Changing.Release();
        }
    }

    private async Task ConnectAgainInTheNewFolderAsync(McpConnection server, CancellationToken cancellationToken)
    {
        await server.Changing.WaitAsync(cancellationToken);
        try
        {
            if (server.State != McpServerState.Connected || !IsCurrent(server))
            {
                return;
            }

            await server.DisposeClientAsync();
            await ConnectAsync(server, cancellationToken);
            log.Write($"mcp {server.Name}: connected again for the new working folder");
        }
        finally
        {
            server.Changing.Release();
        }
    }

    /// <summary>Connects a server and asks for its tools. The caller holds the server's <see cref="McpConnection.Changing"/>.</summary>
    private async Task ConnectAsync(McpConnection server, CancellationToken cancellationToken)
    {
        server.State = McpServerState.Connecting;
        server.Error = null;
        try
        {
            var options = new McpClientOptions
            {
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = (request, ct) => server.WhileAFormIsOpenAsync(() => elicitation.ElicitAsync(server.Name, request!, ct)),
                },
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(server.Config.TimeoutMs, ConnectTimeoutMs)));
            var transport = TransportFactory?.Invoke(server.Name) ?? McpTransports.For(server, workingFolder(), scratchpad, log);
            server.Client = await McpClient.CreateAsync(transport, options, cancellationToken: timeout.Token);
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

    /// <summary>Asks a connected server for its tools (on connect, and when it says they changed), adopts them and keeps them in the cache.</summary>
    private async Task RefreshToolsAsync(McpConnection server, CancellationToken cancellationToken)
    {
        if (server.Client is not { } client)
        {
            return;
        }

        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        List<McpReportedTool> reported = [.. tools.Select(t => new McpReportedTool(t.Name, t.Description, t.JsonSchema.Clone()))];
        Adopt(server, reported, fromCache: false);
        cache.Write(server.Name, reported);
    }

    /// <summary>
    /// Takes a server's reported tools on offer. Definitions whose canonical form is unchanged keep the tools already on offer, so the
    /// same bytes go out and the prompt cache holds even when a server reorders its keys; a real change replaces them, with a notice.
    /// </summary>
    private void Adopt(McpConnection server, IReadOnlyList<McpReportedTool> reported, bool fromCache)
    {
        string hash = McpToolDefinitions.Hash(reported);
        bool replaced = hash != server.DefinitionHash;
        bool changed = replaced && server.DefinitionHash is not null;
        if (replaced)
        {
            // Servers connect side by side, and no two of them may give a tool the same name.
            lock (_shared)
            {
                server.Tools = Name(server, reported);
            }

            server.DefinitionHash = hash;
        }

        server.ToolsFromCache = fromCache;
        if (changed)
        {
            Notice?.Invoke($"{server.Name}: tool definitions changed; the prompt cache starts over");
        }

        if (replaced)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>The names go to the model API, which takes letters, digits, _ and - up to 64 characters; two tools may not end up with one name.</summary>
    private Dictionary<string, McpTool> Name(McpConnection server, IReadOnlyList<McpReportedTool> reported)
    {
        var taken = _servers.Values.Where(s => s != server).SelectMany(s => s.Tools.Keys).ToHashSet();
        var named = new Dictionary<string, McpTool>();
        foreach (var tool in reported)
        {
            string toolName = McpToolDefinitions.WithoutServerPrefix(server.Alias, McpToolDefinitions.Sanitized(tool.Name));
            string wanted = ToolNamePrefix(server.Name) + toolName;
            string name = McpToolDefinitions.UniqueName(wanted, candidate => taken.Contains(candidate) || named.ContainsKey(candidate));
            named[name] = new McpTool(this, server, tool, name);
        }

        return named;
    }
}
