using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>A session with its control pipe open, on a scripted model: what a <c>kc</c> command talks to.</summary>
internal sealed class LiveSession : IDisposable
{
    public LiveSession(SessionHarness h, PendingInput? pending = null, string? agent = null)
    {
        Events = new EventBroadcaster(h.Sink);
        Session = AgentSession.Create(h.Services(), Events, h.Folder, agent, null);
        Controller = new SessionController(Session);
        Server = new ControlServer(Session.Id, ControlTarget.ForController(Controller, pending), Events);
        Control = new SessionControl(h.Paths, h.Store);
    }

    public SessionControl Control { get; }

    public AgentSession Session { get; }

    public SessionController Controller { get; }

    public ControlServer Server { get; }

    public EventBroadcaster Events { get; }

    public string Id => Session.Id;

    public async Task RunAsync(string prompt)
    {
        Controller.Execute(new SendMessage(prompt));
        await FinishRunAsync();
    }

    public async Task FinishRunAsync()
    {
        if (Controller.CurrentRun is { } run)
        {
            await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    public void Dispose()
    {
        Server.Dispose();
        Session.Dispose();
    }
}
