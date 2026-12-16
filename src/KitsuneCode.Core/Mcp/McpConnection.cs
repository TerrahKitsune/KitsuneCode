using KitsuneCode.Core.Config;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary>One of a session's MCP servers: its settings, its connection and the tools it reported last.</summary>
internal sealed class McpConnection(string name, McpServerConfig config)
{
    private readonly Lock _clocks = new();
    private readonly List<CancellationTokenSource> _calls = [];
    private int _openForms;
    private McpServerState _state;

    public string Name { get; } = name;

    /// <summary>The name in tool names: <see cref="Name"/> with what a model API does not take replaced by <c>_</c>.</summary>
    public string Alias { get; } = McpToolDefinitions.Sanitized(name);

    /// <summary>
    /// Held for every change to the connection (a connect, a reconnect, a disconnect, a start for a call), so two callers can't start the
    /// server twice. Each server has its own, so one that hangs holds up no other.
    /// </summary>
    public SemaphoreSlim Changing { get; } = new(1, 1);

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

    /// <summary>The OAuth side of the last connect (an http server); null before any.</summary>
    public McpSignInFlow? SignInFlow { get; set; }

    /// <summary>Why the last connect did not get through a sign-in, if it didn't.</summary>
    public McpSignInOutcome SignInOutcome => SignInFlow?.Outcome ?? McpSignInOutcome.None;

    /// <summary>The variables the agent that wants this server removes from its environment; a server started again gets the same.</summary>
    public IReadOnlyCollection<string> EnvRemove { get; set; } = [];

    /// <summary>A stdio server whose process has ended. (An http server is only known to be down by a failed call.)</summary>
    public bool HasExited => Config.Type == McpTransport.Stdio && State == McpServerState.Connected && Client is { } client && client.Completion.IsCompleted;

    /// <summary>Whether a call can go out on it as it is.</summary>
    public bool IsUp => State == McpServerState.Connected && !HasExited && Client is not null;

    /// <summary>The tools it reported last, live or cached: kept whatever its state, so what is offered does not depend on it being up.</summary>
    public Dictionary<string, McpTool> Tools { get; set; } = [];

    /// <summary>The canonical hash of <see cref="Tools"/>; null until it has reported any.</summary>
    public string? DefinitionHash { get; set; }

    public bool ToolsFromCache { get; set; }

    public McpServerStatus Status()
    {
        if (HasExited)
        {
            string why = Error ?? "the server process has exited; it starts again on the next call to one of its tools";
            return new McpServerStatus(Name, Config.Type, McpServerState.Stopped, Tools.Count, why, ToolsFromCache);
        }

        return new McpServerStatus(Name, Config.Type, State, Tools.Count, Error, ToolsFromCache);
    }

    /// <summary>What the model is told about a call to <paramref name="tool"/> while the user has the server disconnected.</summary>
    public string Offline(string tool) => $"{tool} is offline: the user disconnected the {Name} server.";

    /// <summary>Gives a call the server's time to answer. The time a person spends on a form the server shows is not counted.</summary>
    public void StartClock(CancellationTokenSource call)
    {
        lock (_clocks)
        {
            _calls.Add(call);
            if (_openForms == 0)
            {
                call.CancelAfter(TimeSpan.FromMilliseconds(Config.TimeoutMs));
            }
        }
    }

    public void StopClock(CancellationTokenSource call)
    {
        lock (_clocks)
        {
            _calls.Remove(call);
        }
    }

    /// <summary>Runs <paramref name="ask"/> with the clocks of the calls under way stopped; they start again, from the full time, when it is over.</summary>
    public async ValueTask<ElicitResult> WhileAFormIsOpenAsync(Func<ValueTask<ElicitResult>> ask)
    {
        lock (_clocks)
        {
            _openForms++;
            foreach (var call in _calls)
            {
                call.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        try
        {
            return await ask();
        }
        finally
        {
            lock (_clocks)
            {
                _openForms--;
                if (_openForms == 0)
                {
                    foreach (var call in _calls)
                    {
                        call.CancelAfter(TimeSpan.FromMilliseconds(Config.TimeoutMs));
                    }
                }
            }
        }
    }

    public async Task DisposeClientAsync()
    {
        if (Client is { } client)
        {
            Client = null;
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A dead server can't be closed cleanly.
            }
        }
    }

    /// <summary>Closes the server when its session ends.</summary>
    public async Task CloseAsync()
    {
        await DisposeClientAsync().ConfigureAwait(false);

        // A connect still in progress releases the lock when it ends, so only a free one is disposed.
        if (Changing.Wait(0))
        {
            Changing.Dispose();
        }
    }
}
