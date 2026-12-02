using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>
/// What the control pipe of one live session acts on. The front end supplies how a message is delivered, how a
/// run is cancelled and how a console command is carried out, so the pipe takes the same paths as the keyboard (the
/// full-screen view's run on its UI thread, headless mode's cancellation token).
/// </summary>
/// <param name="session">The session.</param>
/// <param name="running">Whether a turn is running.</param>
/// <param name="pending">The input the session waits for, or null for a front end that has none.</param>
/// <param name="send">Delivers a user message.</param>
/// <param name="cancel">Cancels the running turn.</param>
/// <param name="command">Carries a console command out on the front end (name, argument); null calls <see cref="ConsoleCommands"/> directly, which a front end with nothing to redraw does.</param>
/// <param name="end">What ends the session, for a front end that stays alive between turns.</param>
/// <param name="exitsOnCancel">True when cancelling the run ends the process.</param>
/// <param name="startRun">Starts the run of <see cref="CompactNow"/> or <see cref="ContinueRun"/> on the front end's own turn owner; used by the direct call of <paramref name="command"/>.</param>
public sealed class ControlTarget(
    AgentSession session,
    Func<bool> running,
    PendingInput? pending,
    Func<string, CancellationToken, Task<string>> send,
    Func<CancellationToken, Task<string>> cancel,
    Func<string, string, CancellationToken, Task<CommandResult>>? command = null,
    Action? end = null,
    bool exitsOnCancel = false,
    Action<SessionCommand>? startRun = null)
{
    public const string Queued = "queued";
    public const string Started = "started";
    public const string Cancelled = "cancelled";
    public const string NothingRunning = "idle";

    public const string SwitchAgent = "agent";
    public const string SwitchModel = "model";
    public const string SwitchEffort = "effort";

    /// <summary>True when cancelling the run ends the process (plain <c>kc run</c>), so a caller can wait for it to be gone.</summary>
    public bool ExitsOnCancel => exitsOnCancel;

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
        startRun: controller.Execute);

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

    /// <summary>Carries out a console command (see <see cref="ConsoleCommands"/>) and returns the status after it with what it did. A refusal is a <see cref="SessionException"/>.</summary>
    public async Task<(SessionStatus Status, CommandResult Result)> CommandAsync(string name, string argument, CancellationToken cancellationToken)
    {
        var result = command is null
            ? await new ConsoleCommands(session, running, send, startRun).RunAsync(name, argument, cancellationToken)
            : await command(name, argument, cancellationToken);
        return (Status(), result);
    }

    /// <summary>Checks that this session stays alive between turns (<c>kc run --cli-interactive</c>; others refuse) and returns what ends it, to be run once the reply has gone out.</summary>
    public Action PrepareEnd() => end ?? throw new SessionException($"Session {session.Id} was not started with kc run --cli-interactive, so there is nothing to end; it closes when its run or window does.");

    /// <summary>The text of the last answer the model gave, or null before there is one.</summary>
    public string? LastAnswer() => session.LastAnswer();
}
