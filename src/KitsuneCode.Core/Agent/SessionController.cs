namespace KitsuneCode.Core.Agent;

/// <summary>What a front end, including the control pipe, can ask of a live session.</summary>
public abstract record SessionCommand;

public sealed record SendMessage(string Text, IReadOnlyList<Tools.ToolImage>? Images = null) : SessionCommand;

public sealed record CancelRun : SessionCommand;

public sealed record SwitchAgent(string Name) : SessionCommand;

public sealed record SwitchModel(string Name) : SessionCommand;

/// <summary>Reads the session's agent again after its file changed; the model and effort stay.</summary>
public sealed record ReloadAgent : SessionCommand;

public sealed record SetEffort(string? Level) : SessionCommand;

public sealed record ChangeFolder(string Folder) : SessionCommand;

/// <summary>Compacts now (<c>/compact</c>), as a run: one at a time, cancellable.</summary>
public sealed record CompactNow : SessionCommand;

/// <summary>
/// Runs commands against one session: one run at a time, cancellable. Results arrive as the session's events.
/// </summary>
public sealed class SessionController(AgentSession session)
{
    CancellationTokenSource? _run;
    public Task<RunResult>? CurrentRun { get; private set; }

    public AgentSession Session { get; } = session;
    public bool Running => CurrentRun is { IsCompleted: false };

    void Start(Func<CancellationToken, Task<RunResult>> work)
    {
        if (Running) throw new SessionException("A run is already in progress.");
        _run?.Dispose();
        _run = new CancellationTokenSource();
        var token = _run.Token;
        CurrentRun = Task.Run(() => work(token));
    }

    /// <summary>Applies a command. <see cref="SendMessage"/> starts a run, which is then <see cref="CurrentRun"/>.</summary>
    public void Execute(SessionCommand command)
    {
        switch (command)
        {
            case SendMessage send:
                // Off the caller's thread: a run starts with hooks and MCP connections that would block a UI.
                Start(token => Session.RunAsync(send.Text, token, images: send.Images));
                return;
            case CompactNow:
                Start(async token =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    bool compacted;
                    try { compacted = await Session.CompactAsync("manual", token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return new RunResult("cancelled", ExitCode.Cancelled, new Events.RunTotals(0, 0, 0, 0, 0, null, watch.ElapsedMilliseconds));
                    }
                    return new RunResult(compacted ? "compacted" : "nothing", ExitCode.Ok, new Events.RunTotals(compacted ? 1 : 0, 0, 0, 0, 0, null, watch.ElapsedMilliseconds));
                });
                return;
            case CancelRun:
                _run?.Cancel();
                return;
            case SwitchAgent agent:
                Session.SwitchAgent(agent.Name);
                return;
            case SwitchModel model:
                Session.SwitchModel(model.Name);
                return;
            case ReloadAgent:
                Session.ReloadAgent();
                return;
            case SetEffort effort:
                Session.SetReasoningEffort(effort.Level);
                return;
            case ChangeFolder change:
                if (Running) throw new SessionException("A run is in progress; the folder can change between turns.");
                Session.ChangeFolder(change.Folder);
                return;
            default:
                throw new ArgumentException($"Unknown command {command.GetType().Name}.", nameof(command));
        }
    }
}
