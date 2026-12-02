using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Cli.Ui;

/// <content>What the control pipe does to the window: the same paths as the keyboard, run on the UI thread.</content>
internal sealed partial class ChatWindow
{
    public ControlTarget ControlTargetFor(AgentSession session, PendingInput pending) => new(
        session,
        () => _host.Session == session && _host.Running,
        pending,
        (text, ct) => pending.Waiting is null ? OnUi(() => RemoteSend(session, text), ct) : Task.FromResult(QueueWhileAsking(session, text)),
        ct => pending.Waiting is null ? OnUi(() => RemoteCancel(session), ct) : Task.FromResult(CancelWhileAsking()),
        (what, value, ct) => OnUi(() => RemoteSwitch(session, what, value), ct));

    private Task<string> OnUi(Func<string> action, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        _ = done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        _app.Invoke(() =>
        {
            try
            {
                done.TrySetResult(action());
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        });
        return done.Task;
    }

    // While a dialog is open it runs its own loop, which doesn't serve calls from other threads, so these two (which the dialog
    // doesn't need the window for) act on the session directly; cancelling also closes the dialog.
    private string QueueWhileAsking(AgentSession session, string text)
    {
        session.QueueMessage(text);
        return ControlTarget.Queued;
    }

    private string CancelWhileAsking()
    {
        _host.Controller!.Execute(new CancelRun());
        return ControlTarget.Cancelled;
    }

    /// <summary>A message from outside: steering while a run is going, else a new turn, drawn like a typed one.</summary>
    private string RemoteSend(AgentSession session, string text)
    {
        EnsureOpen(session);
        if (session.FolderMissing)
        {
            throw new SessionException($"The session's folder {session.WorkingFolder} no longer exists.");
        }

        bool steering = _host.Running;
        if (!Send(text, fromInputBox: false))
        {
            throw new SessionException("The session did not take the message.");
        }

        return steering ? ControlTarget.Queued : ControlTarget.Started;
    }

    /// <summary>/agent, /model and /effort with a name: the same command, the same notice.</summary>
    private string RemoteSwitch(AgentSession session, string what, string value)
    {
        EnsureOpen(session);
        if (_host.Running)
        {
            throw new SessionException(ControlTarget.Switching);
        }

        switch (what)
        {
            case ControlTarget.SwitchAgent:
                SwitchAgent(value);
                break;
            case ControlTarget.SwitchModel:
                SwitchModel(value);
                break;
            case ControlTarget.SwitchEffort:
                SetEffort(value);
                break;
            default: throw new SessionException($"Unknown switch {what}.");
        }
        return string.Empty;
    }

    /// <summary>Like Esc-Esc.</summary>
    private string RemoteCancel(AgentSession session)
    {
        EnsureOpen(session);
        if (!_host.Running)
        {
            return ControlTarget.NothingRunning;
        }

        CancelRunNow();
        return ControlTarget.Cancelled;
    }

    private void EnsureOpen(AgentSession session)
    {
        if (_host.Session != session)
        {
            throw new SessionException($"Session {session.Id} was closed.");
        }
    }
}
