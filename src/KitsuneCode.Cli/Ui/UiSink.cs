using KitsuneCode.Core.Events;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary>Hands run events, raised on worker threads, to the window on the UI thread.</summary>
internal sealed class UiSink(IApplication app) : IRunEventSink
{
    private readonly Lock _gate = new();
    private readonly List<RunEvent> _early = [];
    private Action<RunEvent>? _target;

    /// <summary>
    /// Where events go, on the UI thread. Events emitted before it is set (a session opened before the application is
    /// initialized, which notes an interrupted run or a pipe that wouldn't open) wait for it.
    /// </summary>
    public Action<RunEvent>? Target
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
            List<RunEvent> waiting;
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

    public void Emit(RunEvent e)
    {
        lock (_gate)
        {
            if (_target is null)
            {
                _early.Add(e);
                return;
            }
        }
        app.Invoke(() => Target?.Invoke(e));
    }
}
