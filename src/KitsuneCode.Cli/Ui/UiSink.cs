using KitsuneCode.Core.Events;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// Hands run events, raised on worker threads, to the window on the UI thread, in the order they were emitted. Emitting never waits
/// for the UI thread: a call onto it blocks for as long as a dialog is open, and whoever emits (a run, a request on the control
/// pipe that the dialog itself is waiting for) must not be held up by that.
/// </summary>
internal sealed class UiSink(IApplication app) : IRunEventSink
{
    private readonly Lock _gate = new();
    private readonly List<SessionEvent> _early = [];
    private readonly Queue<SessionEvent> _waiting = new();
    private Action<SessionEvent>? _target;
    private bool _delivering;

    /// <summary>
    /// Where events go, on the UI thread. Events emitted before it is set (a session opened before the application is
    /// initialized, which notes an interrupted run or a pipe that wouldn't open) wait for it.
    /// </summary>
    public Action<SessionEvent>? Target
    {
        get
        {
            lock (_gate)
            {
                return _target;
            }
        }

        set
        {
            List<SessionEvent> waiting;
            lock (_gate)
            {
                _target = value;
                waiting = value is null ? [] : [.. _early];
                if (value is not null)
                {
                    _early.Clear();
                }
            }
            foreach (var e in waiting)
            {
                Emit(e);
            }
        }
    }

    public void Emit(SessionEvent e)
    {
        lock (_gate)
        {
            if (_target is null)
            {
                _early.Add(e);
                return;
            }

            _waiting.Enqueue(e);
            if (_delivering)
            {
                return;
            }

            _delivering = true;
        }

        _ = Task.Run(Deliver);
    }

    /// <summary>One delivery runs at a time, so the events keep their order.</summary>
    private void Deliver()
    {
        while (true)
        {
            SessionEvent next;
            lock (_gate)
            {
                if (!_waiting.TryDequeue(out next!))
                {
                    _delivering = false;
                    return;
                }
            }

            app.Invoke(() => Target?.Invoke(next));
        }
    }
}
