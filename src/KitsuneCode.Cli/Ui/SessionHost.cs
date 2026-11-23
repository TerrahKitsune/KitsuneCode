using KitsuneCode.Core.Config;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Cli.Ui;

/// <summary>The full-screen view's current session: open, switch and close, one at a time.</summary>
sealed class SessionHost(SessionServices services, IRunEventSink sink) : IDisposable
{
    readonly SessionServices _services = services;

    public LoadedConfig Config => _services.Config;
    public ISessionStore Store => _services.Store;
    public AgentSession? Session { get; private set; }
    public SessionController? Controller { get; private set; }
    public bool Running => Controller?.Running == true;
    ControlServer? _control;
    Func<AgentSession, ControlTarget>? _controlTarget;
    EventBroadcaster? _controlEvents;

    /// <summary>Opens the control pipe for the open session, and for each session opened after it (the pipe moves with the session).</summary>
    public void EnableControl(Func<AgentSession, ControlTarget> target, EventBroadcaster events)
    {
        _controlTarget = target;
        _controlEvents = events;
        StartControl();
    }

    void StartControl()
    {
        if (_controlTarget is null || Session is not { } session) return;
        try { _control = new ControlServer(session.Id, _controlTarget(session), _controlEvents!); }
        catch (IOException e) { session.Notify($"The control pipe could not be opened: {e.Message}"); }
    }

    void StopControl()
    {
        _control?.Dispose();
        _control = null;
    }

    public AgentSession OpenNew(string folder, string? agent = null, string? model = null)
    {
        Close();
        Session = AgentSession.Create(_services, sink, folder, agent, model);
        return Opened(Session);
    }

    public AgentSession Open(string id, string? agent = null, string? model = null)
    {
        Close();
        Session = AgentSession.Resume(_services, sink, id, agent, model);
        return Opened(Session);
    }

    public void Close()
    {
        if (Running) throw new SessionException("A run is in progress; cancel it first (Esc Esc).");
        StopControl();
        Session?.Dispose();
        Session = null;
        Controller = null;
    }

    /// <summary>The process works in the open session's folder, so hooks and anything else relative follow it.</summary>
    AgentSession Opened(AgentSession session)
    {
        Controller = new SessionController(session);
        if (!session.FolderMissing) Directory.SetCurrentDirectory(session.WorkingFolder);
        StartControl();
        return session;
    }

    /// <summary>On quit: a run still going is cancelled and given a few seconds to save before the session closes.</summary>
    public void Dispose()
    {
        if (Controller is { Running: true } controller)
        {
            controller.Execute(new CancelRun());
            try { controller.CurrentRun!.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
        }
        StopControl();
        try { Session?.Dispose(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        Session = null;
        Controller = null;
    }
}
