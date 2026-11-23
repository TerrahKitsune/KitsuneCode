using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>
/// What the control pipe of one live session acts on. The front end supplies how a message is delivered and how a
/// run is cancelled, so the pipe takes the same paths as the keyboard (the full-screen view's run on its UI thread,
/// headless mode's cancellation token).
/// </summary>
public sealed class ControlTarget(
    AgentSession session, Func<bool> running, PendingInput? pending,
    Func<string, CancellationToken, Task<string>> send, Func<CancellationToken, Task<string>> cancel)
{
    public const string Queued = "queued";
    public const string Started = "started";
    public const string Cancelled = "cancelled";
    public const string NothingRunning = "idle";

    public SessionStatus Status() => SessionStatus.Of(session, running(), pending?.Waiting, Environment.ProcessId);

    /// <summary>Delivers a user message: <see cref="Queued"/> when a run takes it as steering, <see cref="Started"/> when it began a turn.</summary>
    public Task<string> SendAsync(string text, CancellationToken cancellationToken) => send(text, cancellationToken);

    /// <summary>Cancels the running turn like Esc-Esc: <see cref="Cancelled"/>, or <see cref="NothingRunning"/>.</summary>
    public Task<string> CancelAsync(CancellationToken cancellationToken) => cancel(cancellationToken);

    /// <summary>The ordinary path: steering while the controller runs, else a new turn.</summary>
    public static ControlTarget ForController(SessionController controller, PendingInput? pending = null) => new(
        controller.Session, () => controller.Running, pending,
        (text, _) =>
        {
            if (controller.Running)
            {
                controller.Session.QueueMessage(text);
                return Task.FromResult(Queued);
            }
            controller.Execute(new SendMessage(text));
            return Task.FromResult(Started);
        },
        _ =>
        {
            if (!controller.Running) return Task.FromResult(NothingRunning);
            controller.Execute(new CancelRun());
            return Task.FromResult(Cancelled);
        });
}
