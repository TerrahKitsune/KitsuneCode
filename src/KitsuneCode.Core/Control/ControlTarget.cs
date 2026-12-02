using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>
/// What the control pipe of one live session acts on. The front end supplies how a message is delivered and how a
/// run is cancelled, so the pipe takes the same paths as the keyboard (the full-screen view's run on its UI thread,
/// headless mode's cancellation token).
/// </summary>
public sealed class ControlTarget(
    AgentSession session,
    Func<bool> running,
    PendingInput? pending,
    Func<string, CancellationToken, Task<string>> send,
    Func<CancellationToken, Task<string>> cancel,
    Func<string, string, CancellationToken, Task>? switchTo = null,
    Action? end = null,
    bool exitsOnCancel = false)
{
    public const string Queued = "queued";
    public const string Started = "started";
    public const string Cancelled = "cancelled";
    public const string NothingRunning = "idle";
    public const string Switching = "A run is in progress; agent, model and effort change between turns.";

    public const string SwitchAgent = "agent";
    public const string SwitchModel = "model";
    public const string SwitchEffort = "effort";

    /// <summary>True when cancelling the run ends the process (plain <c>kc run</c>), so a caller can wait for it to be gone.</summary>
    public bool ExitsOnCancel => exitsOnCancel;

    /// <summary>Switches straight on the session (no window to keep in step).</summary>
    public static Func<string, string, CancellationToken, Task> SwitchOn(AgentSession session) => (what, value, _) =>
    {
        switch (what)
        {
            case SwitchAgent:
                session.SwitchAgent(value);
                break;
            case SwitchModel:
                session.SwitchModel(value);
                break;
            case SwitchEffort:
                session.SetReasoningEffort(value);
                break;
            default: throw new SessionException($"Unknown switch {what}.");
        }
        return Task.CompletedTask;
    };

    /// <summary>The ordinary path: steering while the controller runs, else a new turn.</summary>
    public static ControlTarget ForController(SessionController controller, PendingInput? pending = null) => new(
        controller.Session,
        () => controller.Running,
        pending,
        (text, _) =>
        {
            if (controller.Running)
            {
                if (!controller.Session.TryQueueMessage(text))
                {
                    throw new SessionException("The run is past its last step and can't take the message.");
                }

                return Task.FromResult(Queued);
            }
            controller.Execute(new SendMessage(text));
            return Task.FromResult(Started);
        },
        _ =>
        {
            if (!controller.Running)
            {
                return Task.FromResult(NothingRunning);
            }

            controller.Execute(new CancelRun());
            return Task.FromResult(Cancelled);
        },
        SwitchOn(controller.Session));

    public SessionStatus Status() => SessionStatus.Of(session, running(), pending?.Waiting, Environment.ProcessId);

    public IReadOnlyList<PendingInfo> Pending() => pending?.List() ?? [];

    /// <summary>Answers pending input, as the dialog would.</summary>
    public void Answer(string pendingId, System.Text.Json.Nodes.JsonObject answer)
    {
        if (pending is null)
        {
            throw new SessionException($"No pending input {pendingId}.");
        }

        pending.Answer(pendingId, answer);
    }

    /// <summary>Delivers a user message: <see cref="Queued"/> when a run takes it as steering, <see cref="Started"/> when it began a turn.</summary>
    public Task<string> SendAsync(string text, CancellationToken cancellationToken) => send(text, cancellationToken);

    /// <summary>Cancels the running turn like Esc-Esc: <see cref="Cancelled"/>, or <see cref="NothingRunning"/>.</summary>
    public Task<string> CancelAsync(CancellationToken cancellationToken) => cancel(cancellationToken);

    /// <summary>Switches agent, model or effort between turns (<paramref name="what"/> is <see cref="SwitchAgent"/> and so on) and returns the new status.</summary>
    public async Task<SessionStatus> SwitchAsync(string what, string value, CancellationToken cancellationToken)
    {
        if (running())
        {
            throw new SessionException(Switching);
        }

        if (switchTo is null)
        {
            throw new SessionException("This session can't switch " + what + ".");
        }

        await switchTo(what, value, cancellationToken);
        return Status();
    }

    /// <summary>Checks that this session stays alive between turns (<c>kc run --cli-interactive</c>; others refuse) and returns what ends it, to be run once the reply has gone out.</summary>
    public Action PrepareEnd() => end ?? throw new SessionException($"Session {session.Id} was not started with kc run --cli-interactive, so there is nothing to end; it closes when its run or window does.");

    /// <summary>The text of the last answer the model gave, or null before there is one.</summary>
    public string? LastAnswer() => session.LastAnswer();
}
