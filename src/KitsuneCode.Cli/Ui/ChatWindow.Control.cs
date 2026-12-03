using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Tools;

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
        (name, argument, ct) => RemoteCommand(session, pending, name, argument, ct),
        sendWithImages: (text, images, ct) => pending.Waiting is null ? OnUi(() => RemoteSend(session, text, images: images), ct) : Task.FromResult(QueueWhileAsking(session, text, images)));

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
    private string QueueWhileAsking(AgentSession session, string text, IReadOnlyList<ToolImage>? images = null)
    {
        session.QueueMessage(text, images);
        return ControlTarget.Queued;
    }

    private string CancelWhileAsking()
    {
        _host.Controller!.Execute(new CancelRun());
        return ControlTarget.Cancelled;
    }

    /// <summary>A message from outside: steering while a run is going, else a new turn, drawn like a typed one.</summary>
    private string RemoteSend(AgentSession session, string text, bool fromInputBox = false, IReadOnlyList<ToolImage>? images = null)
    {
        EnsureOpen(session);
        if (session.FolderMissing)
        {
            throw new SessionException($"The session's folder {session.WorkingFolder} no longer exists.");
        }

        bool steering = _host.Running;
        if (!Send(text, fromInputBox, images))
        {
            throw new SessionException("The session did not take the message.");
        }

        return steering ? ControlTarget.Queued : ControlTarget.Started;
    }

    /// <summary>
    /// A console command from outside: the table runs on the UI thread as the slash command would (without its confirmation), then the window shows what it
    /// did. While a dialog is open its own loop runs on the UI thread and serves no other call, so the command is refused instead of waiting for it.
    /// </summary>
    private Task<CommandResult> RemoteCommand(AgentSession session, PendingInput pending, string name, string argument, CancellationToken cancellationToken)
    {
        if (pending.Waiting is not null || Dialogs.IsOpen)
        {
            throw new SessionException("A dialog is open in the window (a prompt, a picker or a confirmation); answer or close it first.");
        }

        var done = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        _ = done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        _app.Invoke(async () =>
        {
            try
            {
                EnsureOpen(session);

                // Provider files may have been edited by hand since they were read.
                if (ConsoleCommands.Canonical(name) == "model")
                {
                    _host.ReloadConfig();
                }

                var result = await TableFor(session, typed: false).RunAsync(name, argument, cancellationToken).ConfigureAwait(false);
                _app.Invoke(() =>
                {
                    try
                    {
                        ShowRemote(ConsoleCommands.Canonical(name), result);
                        done.TrySetResult(result);
                    }
                    catch (Exception e)
                    {
                        done.TrySetException(e);
                    }
                });
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        });
        return done.Task;
    }

    /// <summary>Shows what a command from outside did. A prompt taken back by undo goes into the input box only when nothing is typed there.</summary>
    private void ShowRemote(string name, CommandResult result)
    {
        if (name != "undo")
        {
            Present(name, result);
            return;
        }

        ShowSession();
        if (result.Undone is { } undone && _input.Text.Length == 0)
        {
            _input.Text = undone.Prompt;
            _input.CaretOffset = _input.Text.Length;
        }

        Notice(result.Text);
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
