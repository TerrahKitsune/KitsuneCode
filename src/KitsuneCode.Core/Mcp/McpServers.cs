using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary><c>Stopped</c>: it was running and has ended (a stdio server exited); the next call to one of its tools starts it again.</summary>
public enum McpServerState { NotStarted, Connecting, Connected, Failed, Stopped }

public sealed record McpServerStatus(string Name, McpTransport Transport, McpServerState State, int ToolCount, string? Error);

/// <summary>Answers an MCP server's elicitation (a form for the user).</summary>
public interface IElicitationHandler
{
    ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken);
}

/// <summary>Headless: answers every elicitation at once with a fixed action (decline by default).</summary>
public sealed class FixedElicitationAnswer(string action) : IElicitationHandler
{
    public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new ElicitResult { Action = action });
}

/// <summary>
/// A session's MCP servers. A server is connected the first time an agent that lists its tools runs, and stays
/// connected for the session; stdio servers are children of this process and so live in the session's job.
/// Tools are named <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.
/// </summary>
public sealed partial class McpServers(McpConfig config, Func<string> workingFolder, IElicitationHandler elicitation, FileLog log) : IAsyncDisposable
{
    public McpServers(McpConfig config, string workingFolder, IElicitationHandler elicitation, FileLog log)
        : this(config, () => workingFolder, elicitation, log) { }

    /// <summary>The start of every MCP tool's name: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    public const string ToolPrefix = "mcp__";

    readonly Dictionary<string, Server> _servers = config.Servers.ToDictionary(s => s.Key, s => new Server(s.Key, s.Value));

    public IReadOnlyList<McpServerStatus> Status() =>
        [.. _servers.Values.Select(s => s.HasExited
            ? new McpServerStatus(s.Name, s.Config.Type, McpServerState.Stopped, s.Tools.Count, s.Error ?? "the server process has exited; it starts again on the next call to one of its tools")
            : new McpServerStatus(s.Name, s.Config.Type, s.State, s.Tools.Count, s.Error))];

    /// <summary>The tools of every connected server (and of one that stopped or is starting, which a call starts again), as they stand now.</summary>
    public IEnumerable<ITool> Tools => _servers.Values.Where(s => s.State is McpServerState.Connected or McpServerState.Stopped or McpServerState.Connecting).SelectMany(s => s.Tools.Values);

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
                if (server.State == McpServerState.Failed) notice($"MCP server {server.Name} failed to start: {server.Error}");
            }
        }
        finally { _connecting.Release(); }
    }

    /// <summary>One connect at a time, so two callers can't start the same server twice.</summary>
    readonly SemaphoreSlim _connecting = new(1, 1);

    /// <summary>
    /// Starts or reconnects a server that is down, for a call that found it so, once: callers that wait on the same lock find it
    /// up and don't start it again. Null on success, else why not. A failure leaves the server <see cref="McpServerState.Stopped"/>
    /// with its tools offered, so the next call tries again. <paramref name="stale"/> is the client a failed call used: if another
    /// caller has replaced it since, there is nothing left to do.
    /// </summary>
    async Task<string?> RestartAsync(Server server, CancellationToken cancellationToken, McpClient? stale = null)
    {
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            if (server.State == McpServerState.Connected && !server.HasExited && server.Client is not null && !ReferenceEquals(server.Client, stale)) return null;
            var tools = server.Tools;
            await server.DisposeClientAsync();
            server.Tools = tools; // still offered while it starts, so calls waiting on it find their tool
            try { await ConnectAsync(server, cancellationToken); }
            catch (OperationCanceledException)
            {
                server.Tools = tools;
                server.State = McpServerState.Stopped;
                throw;
            }
            if (server.State == McpServerState.Connected) { log.Write($"mcp {server.Name}: started again for a call"); return null; }
            string why = $"MCP server {server.Name} could not be started again: {server.Error}";
            server.Tools = tools;
            server.State = McpServerState.Stopped;
            server.Error = why;
            return why;
        }
        finally { _connecting.Release(); }
    }

    /// <summary>Marks a server whose process ended during a call, so the next call starts it again.</summary>
    void MarkStopped(Server server, string why)
    {
        server.State = McpServerState.Stopped;
        server.Error = why;
        log.Write($"mcp {server.Name}: {why}");
    }

    public async Task<McpServerStatus> ReconnectAsync(string name, AgentConfig agent, CancellationToken cancellationToken)
    {
        var server = _servers.TryGetValue(name, out var s) ? s : throw new ArgumentException($"No MCP server named {name}.");
        await _connecting.WaitAsync(cancellationToken);
        try
        {
            server.EnvRemove = agent.EnvRemove;
            await server.DisposeClientAsync();
            await ConnectAsync(server, cancellationToken);
        }
        finally { _connecting.Release(); }
        return Status().Single(st => st.Name == name);
    }

    /// <summary>A server is wanted when the agent offers some of its tools, or a command wraps one of them (the tool itself may be <c>deny</c>).</summary>
    static bool Wanted(AgentConfig agent, string server) =>
        agent.Tools.Where(t => t.Value != Permission.Deny).Any(t => KeyCouldMatchServer(t.Key, server))
        || agent.Commands.Values.Any(c => c.Tool.StartsWith($"{ToolPrefix}{server}__", StringComparison.Ordinal));

    /// <summary>Whether a tools key can match a tool of <paramref name="server"/>: the server segment of <c>mcp__server__tool</c> may itself be a wildcard, as in <c>mcp__*__get_*</c>.</summary>
    static bool KeyCouldMatchServer(string key, string server)
    {
        const string Prefix = ToolPrefix;
        if (key.StartsWith($"{Prefix}{server}__", StringComparison.Ordinal)) return true;
        if (!key.Contains('*')) return false;
        // A key that names no server could still match any of this server's tools: it can if what it fixes before its first * is not at odds with "mcp__server__".
        if (!key.StartsWith(Prefix, StringComparison.Ordinal))
        {
            string fixedStart = key[..key.IndexOf('*')], candidate = $"{Prefix}{server}__";
            return candidate.StartsWith(fixedStart, StringComparison.Ordinal);
        }
        string rest = key[Prefix.Length..];
        int end = rest.IndexOf("__", StringComparison.Ordinal);
        return PermissionRules.Wildcard(end < 0 ? rest : rest[..end]).IsMatch(server);
    }

    async Task ConnectAsync(Server server, CancellationToken cancellationToken)
    {
        server.State = McpServerState.Connecting;
        server.Error = null;
        try
        {
            // MCP roots are deprecated in the newest spec, but servers such as chrome-devtools-mcp still use them to limit file access.
#pragma warning disable MCP9005
            var options = new McpClientOptions
            {
                Capabilities = new ClientCapabilities { Roots = new RootsCapability { ListChanged = true } },
                Handlers = new McpClientHandlers
                {
                    RootsHandler = (_, _) => ValueTask.FromResult(new ListRootsResult { Roots = [new Root { Uri = new Uri(workingFolder()).AbsoluteUri, Name = Path.GetFileName(workingFolder().TrimEnd(Path.DirectorySeparatorChar)) }] }),
                    ElicitationHandler = (request, ct) => elicitation.ElicitAsync(server.Name, request!, ct),
                },
            };
#pragma warning restore MCP9005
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

    /// <summary>How long a server may take to start and list its tools, whatever its calls are allowed to take.</summary>
    public const int ConnectTimeoutMs = 60_000;

    /// <summary>Tests connect a server in-process instead of starting it.</summary>
    internal Func<string, IClientTransport>? TransportFactory { get; init; }

    /// <summary>Tells every connected server the working folder changed, so it asks for the roots again.</summary>
    public async Task NotifyRootsChangedAsync()
    {
        foreach (var server in _servers.Values.Where(s => s.State == McpServerState.Connected && s.Client is not null))
        {
#pragma warning disable MCP9005
            try { await server.Client!.SendNotificationAsync(NotificationMethods.RootsListChangedNotification); }
#pragma warning restore MCP9005
            catch (Exception e) when (e is not OperationCanceledException) { log.Write($"mcp {server.Name}: roots notification failed", e); }
        }
    }

    IClientTransport Transport(Server server)
    {
        var c = server.Config;
        if (c.Type == McpTransport.Http)
        {
            string url = EnvReference.Expand(c.Url!);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint))
                throw new SecretException($"The url of MCP server {server.Name} is not an absolute URL once {{env:…}} is filled in ({c.Url}).");
            var headers = c.Headers.ToDictionary(h => h.Key, h => EnvReference.Expand(h.Value));
            return new HttpClientTransport(
                new HttpClientTransportOptions { Name = server.Name, Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers },
                new HttpClient(new ContentLengthHandler()) { Timeout = Timeout.InfiniteTimeSpan }, ownsHttpClient: true);
        }

        var env = new Dictionary<string, string?>();
        foreach (var name in server.EnvRemove) env[name] = null;
        env[ToolProcess.Variable] = "1";
        foreach (var (name, value) in c.Env) env[name] = EnvReference.Expand(value);
        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server.Name,
            Command = KitsunePaths.Expand(EnvReference.Expand(c.Command!)),
            Arguments = [.. c.Args.Select(a => KitsunePaths.Expand(EnvReference.Expand(a)))],
            WorkingDirectory = workingFolder(),
            EnvironmentVariables = env,
            StandardErrorLines = line => log.Write($"mcp {server.Name} stderr: {line}"),
        });
    }

    /// <summary>
    /// Sends request bodies with a Content-Length instead of chunked: the mGBA server can't read chunked requests, and
    /// the SDK then reports "response completed without a reply".
    /// </summary>
    sealed class ContentLengthHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is { } content) await content.LoadIntoBufferAsync(cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    async Task RefreshToolsAsync(Server server, CancellationToken cancellationToken)
    {
        if (server.Client is not { } client) return;
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        // The names go to the model API, which takes letters, digits, _ and - up to 64 characters; two tools may not end up with one name.
        var taken = _servers.Values.Where(s => s != server).SelectMany(s => s.Tools.Keys).ToHashSet();
        var named = new Dictionary<string, McpTool>();
        foreach (var t in tools)
        {
            string name = UniqueName($"{ToolPrefix}{server.Alias}__{Sanitized(t.Name)}", taken, named);
            named[name] = new McpTool(this, server, t, name);
        }
        server.Tools = named;
    }

    volatile bool _disposed;

    const int MaxToolNameLength = 64;

    internal static string Sanitized(string text) => UnsafeNameCharacters().Replace(text, "_");

    /// <summary>Whether a <c>tools</c> key naming an MCP tool uses only characters a tool name can hold (wildcards allowed); the names the model sees are sanitised, so a key with other characters never matches.</summary>
    internal static bool IsMatchableKey(string key) => !UnsafeKeyCharacters().IsMatch(key);

    static string UniqueName(string name, HashSet<string> taken, Dictionary<string, McpTool> named)
    {
        if (name.Length > MaxToolNameLength) name = name[..MaxToolNameLength];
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

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        // Callers block on this from the UI thread (closing a session), so no await may resume on a captured context.
        foreach (var server in _servers.Values) await server.DisposeClientAsync().ConfigureAwait(false);
    }

    sealed class Server(string name, McpServerConfig config)
    {
        public string Name { get; } = name;
        /// <summary>The name in tool names: <see cref="Name"/> with what a model API does not take replaced by <c>_</c>.</summary>
        public string Alias { get; } = Sanitized(name);
        public McpServerConfig Config { get; } = config;
        public McpServerState State { get; set; }
        public string? Error { get; set; }
        public McpClient? Client { get; set; }

        /// <summary>The variables the agent that connected this server removes from its environment; a server started again gets the same.</summary>
        public IReadOnlyCollection<string> EnvRemove { get; set; } = [];

        /// <summary>A stdio server whose process has ended. (An http server is only known to be down by a failed call.)</summary>
        public bool HasExited => Config.Type == McpTransport.Stdio && State == McpServerState.Connected && Client is { } c && c.Completion.IsCompleted;
        public Dictionary<string, McpTool> Tools { get; set; } = [];

        public async Task DisposeClientAsync()
        {
            Tools = [];
            if (Client is { } client)
            {
                Client = null;
                try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* a dead server can't be closed cleanly */ }
            }
        }
    }

    /// <summary>One MCP tool. Its result text is the concatenated text content; other content is named in brackets.</summary>
    sealed class McpTool(McpServers owner, Server server, McpClientTool tool, string name) : ITool
    {
        public string Name { get; } = name;
        public string Description => tool.Description ?? "";
        public JsonElement Parameters => tool.JsonSchema;

        /// <summary>A stdio server whose process ended while a call was on it (the client's completion follows the failed call by a moment).</summary>
        static async Task<bool> EndedTheServerAsync(Server server) =>
            server.Config.Type == McpTransport.Stdio && server.Client is { } client && await Task.WhenAny(client.Completion, Task.Delay(1000)) == client.Completion;

        /// <summary>Refused connection or an unknown session: the request was never processed, so sending it again can't repeat it.</summary>
        static bool NeverReachedTheServer(Exception e) =>
            e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound }
            || e.InnerException is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound };

        public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            var arguments = input.ValueKind == JsonValueKind.Object
                ? input.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
                : [];

            // A server found down before the call is started again and the call runs on it. A call that is already
            // on its way is never repeated: it may have run.
            string? restarted = null;
            if (server.State != McpServerState.Connected || server.HasExited || server.Client is null)
            {
                if (await owner.RestartAsync(server, cancellationToken) is { } why) return ToolResult.Error(why);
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
                        if (await owner.RestartAsync(server, cancellationToken, used) is { } why) return ToolResult.Error(why);
                        restarted = $"(MCP server {server.Name} had lost its connection and was reconnected for this call.)\n";
                        continue;
                    }
                    return ToolResult.Error($"{Name} failed: {e.Message}");
                }
            }
            var text = new StringBuilder();
            var images = new List<ToolImage>();
            foreach (var block in result.Content)
            {
                if (text.Length > 0) text.Append('\n');
                if (block is ImageContentBlock image)
                {
                    var saved = ToolImage.Save(image.DecodedData.ToArray(), image.MimeType, context.SessionLogDir, context.CallId, images.Count + 1);
                    images.Add(saved);
                    text.Append(saved.Placeholder);
                    continue;
                }
                text.Append(block switch
                {
                    TextContentBlock t => t.Text,
                    AudioContentBlock a => $"[audio {a.MimeType}]",
                    EmbeddedResourceBlock r => $"[resource {r.Resource.Uri}]",
                    ResourceLinkBlock l => $"[resource link {l.Uri}]",
                    _ => $"[{block.Type}]",
                });
            }
            return new ToolResult(restarted + text, result.IsError == true) { Images = images };
        }
    }
}
