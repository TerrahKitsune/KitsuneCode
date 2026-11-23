using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Cli.Ui;

/// <summary>What the control pipe does to the window: the same paths as the keyboard, run on the UI thread.</summary>
sealed partial class ChatWindow
{
    public ControlTarget ControlTargetFor(AgentSession session, PendingInput pending) => new(
        session, () => _host.Session == session && _host.Running, pending,
        (text, ct) => OnUi(() => RemoteSend(session, text), ct), ct => OnUi(() => RemoteCancel(session), ct));

    Task<string> OnUi(Func<string> action, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        _app.Invoke(() =>
        {
            try { done.TrySetResult(action()); }
            catch (Exception e) { done.TrySetException(e); }
        });
        return done.Task;
    }

    /// <summary>A message from outside: steering while a run is going, else a new turn, drawn like a typed one.</summary>
    string RemoteSend(AgentSession session, string text)
    {
        EnsureOpen(session);
        if (session.FolderMissing) throw new SessionException($"The session's folder {session.WorkingFolder} no longer exists.");
        bool steering = _host.Running;
        if (!Send(text)) throw new SessionException("The session did not take the message.");
        return steering ? ControlTarget.Queued : ControlTarget.Started;
    }

    /// <summary>Like Esc-Esc.</summary>
    string RemoteCancel(AgentSession session)
    {
        EnsureOpen(session);
        if (!_host.Running) return ControlTarget.NothingRunning;
        CancelRunNow();
        return ControlTarget.Cancelled;
    }

    void EnsureOpen(AgentSession session)
    {
        if (_host.Session != session) throw new SessionException($"Session {session.Id} was closed.");
    }
}
