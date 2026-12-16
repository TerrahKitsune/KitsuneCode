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

    /// <summary>Refuses <see cref="ContinueRun"/> when the model owes no reply.</summary>
    public static void EnsureCanContinue(AgentSession session)
    {
        if (!session.CanContinue)
        {
            throw new SessionException(session.Context().LastOrDefault()?.Finish == "length"
                ? "The last reply stopped at the output limit, so the model owes nothing more: send a prompt to have it go on."
                : "Nothing to continue: the model has answered. Send a prompt.");
        }
    }

    /// <summary>Applies a command. <see cref="SendMessage"/>, <see cref="RunScheduled"/>, <see cref="ContinueRun"/>, <see cref="CompactNow"/>, <see cref="ReviewNow"/> and <see cref="GoalNow"/> start a run, which is then <see cref="CurrentRun"/>.</summary>
    public void Execute(SessionCommand command)
    {
        switch (command)
        {
            case SendMessage send:
                // Off the caller's thread: a run starts with hooks and MCP connections that would block a UI.
                Start(token => Session.RunTurnAsync(send.Text, send.Images, token));
                return;
            case RunScheduled scheduled:
                Start(token => Session.RunScheduledAsync(scheduled.Entry, token));
                return;
            case ContinueRun:
                EnsureCanContinue(Session);
                Start(token => Session.RunTurnAsync(prompt: null, images: null, token));
                return;
            case GoalNow goal:
                EnsureIdle();
                Session.SetGoal(goal.Text);
                Start(token => Session.GoalRunAsync(goal.Text, images: null, startedNow: true, token));
                return;
            case CompactNow:
                Start(Session.CompactRunAsync);
                return;
            case ReviewNow review:
                Start(token => Session.ReviewRunAsync(review.Text, token));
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

    private void EnsureIdle()
    {
        if (Running)
        {
            throw new SessionException("A run is already in progress.");
        }
    }

    private void Start(Func<CancellationToken, Task<RunResult>> work)
    {
        EnsureIdle();

        _run?.Dispose();
        _run = new CancellationTokenSource();
        var token = _run.Token;
        CurrentRun = Task.Run(() => work(token));
    }
}
