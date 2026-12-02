namespace KitsuneCode.Core.Agent;

/// <summary>
/// Runs commands against one session: one run at a time, cancellable. Results arrive as the session's events.
/// </summary>
public sealed class SessionController(AgentSession session) : IDisposable
{
    private CancellationTokenSource? _run;

    public Task<RunResult>? CurrentRun { get; private set; }

    public AgentSession Session { get; } = session;
    public bool Running => CurrentRun is { IsCompleted: false };

    /// <summary>Applies a command. <see cref="SendMessage"/>, <see cref="ContinueRun"/> and <see cref="CompactNow"/> start a run, which is then <see cref="CurrentRun"/>.</summary>
    public void Execute(SessionCommand command)
    {
        switch (command)
        {
            case SendMessage send:
                // Off the caller's thread: a run starts with hooks and MCP connections that would block a UI.
                Start(token => Session.RunAsync(send.Text, token, images: send.Images));
                return;
            case ContinueRun:
                if (!Session.CanContinue)
                {
                    throw new SessionException(Session.Context().LastOrDefault()?.Finish == "length"
                        ? "The last reply stopped at the output limit, so the model owes nothing more: send a prompt to have it go on."
                        : "Nothing to continue: the model has answered. Send a prompt.");
                }

                Start(Session.ContinueAsync);
                return;
            case CompactNow:
                Start(async token =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    bool compacted;
                    try
                    {
                        compacted = await Session.CompactAsync("manual", token);
                    }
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
                if (Running)
                {
                    throw new SessionException("A run is in progress; the folder can change between turns.");
                }

                Session.ChangeFolder(change.Folder);
                return;
            default:
                throw new ArgumentException($"Unknown command {command.GetType().Name}.", nameof(command));
        }
    }

    public void Dispose()
    {
        // A run that is still going holds the token, so its source is left to the collector rather than disposed under it.
        if (!Running)
        {
            _run?.Dispose();
        }
    }

    private void Start(Func<CancellationToken, Task<RunResult>> work)
    {
        if (Running)
        {
            throw new SessionException("A run is already in progress.");
        }

        _run?.Dispose();
        _run = new CancellationTokenSource();
        var token = _run.Token;
        CurrentRun = Task.Run(() => work(token));
    }
}
