using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Cli.Ui;

/// <summary>The full-screen view's current session: open, switch and close, one at a time.</summary>
internal sealed class SessionHost(SessionServices services, IRunEventSink sink) : IDisposable
{
    private readonly SessionServices _services = services;
    private ControlServer? _control;
    private Func<AgentSession, ControlTarget>? _controlTarget;
    private EventBroadcaster? _controlEvents;

    public LoadedConfig Config => _services.Config;

    /// <summary>The HTTP client for provider calls that are not model calls (the model list).</summary>
    public HttpClient Http { get; init; } = new();

    /// <summary>Gives the reader of a provider's account for the status bar's balance; unset, the type's own reader on <see cref="Http"/>.</summary>
    public Func<string, ProviderConfig, IAccountReader?>? AccountReaderFor { get; init; }
    public ISessionStore Store => _services.Store;

    /// <summary>Move, delete and re-point stored sessions, with the checks <c>kc sessions</c> makes too.</summary>
    public SessionAdmin Admin { get; } = new(services.Config.Paths, services.Store);
    public AgentSession? Session { get; private set; }
    public SessionController? Controller { get; private set; }
    public bool Running => Controller?.Running == true;

    public IAccountReader? AccountReader(string provider, ProviderConfig config) =>
        AccountReaderFor is { } readerFor ? readerFor(provider, config) : AccountReaders.For(provider, config, Http);

    /// <summary>
    /// Reads the config again (after <c>/providers</c> changed something, or before <c>/model</c>), with the agents that were loaded by path read again from their
    /// files. Open sessions carry on; they see it the next time they look.
    /// </summary>
    public void ReloadConfig()
    {
        var current = _services.Config;
        var config = ConfigLoader.Load(current.Paths);
        foreach (var agent in current.Agents.Values.Where(a => a.File is { } file && !ToolPaths.IsInside(file, current.Paths.AgentsDir)))
        {
            config = AgentFile.Add(config, agent.File!, out _);
        }

        _services.Config = config;
    }

    /// <summary>Opens the control pipe for the open session, and for each session opened after it (the pipe moves with the session).</summary>
    public void EnableControl(Func<AgentSession, ControlTarget> target, EventBroadcaster events)
    {
        _controlTarget = target;
        _controlEvents = events;
        StartControl();
    }

    /// <summary>Opens the new session before closing the current one, so a session that can't be opened leaves the current one in place.</summary>
    public AgentSession OpenNew(string folder, string? agent = null, string? model = null) =>
        Replace(() => AgentSession.Create(_services, sink, folder, agent, model));

    public AgentSession Open(string id, string? agent = null, string? model = null, string? fallbackAgent = null) =>
        Replace(() => AgentSession.Resume(_services, sink, id, agent, model, fallbackAgent: fallbackAgent));

    public void Close()
    {
        if (Running)
        {
            throw new SessionException("A run is in progress; cancel it first (Esc Esc).");
        }

        StopControl();
        Session?.Dispose();
        Session = null;
        Controller?.Dispose();
        Controller = null;
    }

    /// <summary>On quit: a run still going is cancelled and given a few seconds to save before the session closes.</summary>
    public void Dispose()
    {
        if (Controller is { Running: true } controller)
        {
            controller.Execute(new CancelRun());
            try
            {
                controller.CurrentRun!.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException e)
            {
                Session?.Log.Write("the run ended in an error while the session closed", e.GetBaseException());
            }
        }
        StopControl();
        var closing = Session;
        try
        {
            closing?.Dispose();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            closing?.Log.Write("the session could not be released cleanly", e);
        }
        Session = null;
        Controller?.Dispose();
        Controller = null;
    }

    private void StartControl()
    {
        if (_controlTarget is null || Session is not { } session)
        {
            return;
        }

        try
        {
            _control = new ControlServer(session.Id, _controlTarget(session), _controlEvents!);
        }
        catch (IOException e)
        {
            session.Notify($"The control pipe could not be opened: {e.Message}");
        }
    }

    private void StopControl()
    {
        _control?.Dispose();
        _control = null;
    }

    private AgentSession Replace(Func<AgentSession> open)
    {
        if (Running)
        {
            throw new SessionException("A run is in progress; cancel it first (Esc Esc).");
        }

        var opened = open();
        Close();
        Session = opened;
        return Opened(opened);
    }

    /// <summary>The process works in the open session's folder, so hooks and anything else relative follow it.</summary>
    private AgentSession Opened(AgentSession session)
    {
        Controller = new SessionController(session);
        if (!session.FolderMissing)
        {
            Directory.SetCurrentDirectory(session.WorkingFolder);
        }

        StartControl();
        return session;
    }
}
