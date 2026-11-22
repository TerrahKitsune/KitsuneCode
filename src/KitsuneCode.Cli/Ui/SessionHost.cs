using KitsuneCode.Core.Config;
using KitsuneCode.Core.Agent;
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

    public AgentSession OpenNew(string folder, string? agent = null, string? model = null)
    {
        Close();
        Session = AgentSession.Create(_services, sink, folder, agent, model);
        Controller = new SessionController(Session);
        return Session;
    }

    public AgentSession Open(string id, string? agent = null, string? model = null)
    {
        Close();
        Session = AgentSession.Resume(_services, sink, id, agent, model);
        Controller = new SessionController(Session);
        return Session;
    }

    public void Close()
    {
        if (Running) throw new SessionException("A run is in progress; cancel it first (Esc Esc).");
        Session?.Dispose();
        Session = null;
        Controller = null;
    }

    public void Dispose() => Close();
}
