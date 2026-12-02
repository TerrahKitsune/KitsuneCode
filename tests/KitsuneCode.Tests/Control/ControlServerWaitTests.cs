using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>What <c>kc wait</c> and <c>kc send --wait</c> answer, and when the server lets go of a waiter.</summary>
public class ControlServerWaitTests
{
    private static readonly RunTotals NoTotals = new(1, 0, 0, 0, 0, null, 0);

    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token;

    [Fact]
    public async Task Send_and_wait_ignores_the_end_of_a_turn_the_message_missed()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var target = new ControlTarget(
            session,
            () => true,
            null,
            (text, _) =>
            {
                session.QueueMessage(text);
                return Task.FromResult(ControlTarget.Queued);
            },
            _ => Task.FromResult(ControlTarget.NothingRunning));
        using var server = new ControlServer(session.Id, target, events);
        var control = new SessionControl(h.Paths, h.Store);

        var wait = control.SendAndWaitAsync(session.Id, "late", null, Timeout);
        await Wait.UntilAsync(() => session.HasQueued, TestContext.Current.CancellationToken);
        Assert.True(session.HasQueued);

        // The turn ends with the message still queued: it is for the next turn, so this end is not its answer.
        events.Emit(new RunDone("stop", 0, NoTotals));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);

        session.UnqueueAll();
        events.Emit(new RunDone("stop", 0, NoTotals));
        var outcome = await wait.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("finished", outcome.Outcome);
    }

    [Fact]
    public async Task Send_and_wait_ends_when_the_turn_that_would_have_taken_the_message_was_cancelled()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var target = new ControlTarget(
            session,
            () => false,
            null,
            (text, _) =>
            {
                session.QueueMessage(text);
                return Task.FromResult(ControlTarget.Queued);
            },
            _ => Task.FromResult(ControlTarget.NothingRunning));
        using var server = new ControlServer(session.Id, target, events);
        var control = new SessionControl(h.Paths, h.Store);

        var wait = control.SendAndWaitAsync(session.Id, "late", null, Timeout);
        await Wait.UntilAsync(() => session.HasQueued, TestContext.Current.CancellationToken);

        // Esc-Esc hands the queued message back and no further turn-end event comes.
        session.UnqueueAll();
        var outcome = await wait.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("finished", outcome.Outcome);
    }

    [Fact]
    public async Task Waiting_on_an_idle_session_does_not_report_the_turn_end_of_another_session_on_the_same_broadcaster()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var first = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var firstServer = new ControlServer(first.Id, new ControlTarget(first, () => false, null, (_, _) => Task.FromResult(ControlTarget.Started), _ => Task.FromResult(ControlTarget.NothingRunning)), events);
        events.Emit(new RunDone("cancelled", 130, NoTotals));

        using var second = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var secondServer = new ControlServer(second.Id, new ControlTarget(second, () => false, null, (_, _) => Task.FromResult(ControlTarget.Started), _ => Task.FromResult(ControlTarget.NothingRunning)), events);
        var control = new SessionControl(h.Paths, h.Store);

        var outcome = await control.WaitAsync(second.Id, null, Timeout);

        Assert.Equal("finished", outcome.Outcome);
        Assert.Null(outcome.Done);
        Assert.Equal(0, outcome.ExitCode);
    }

    [Fact]
    public async Task Disposing_the_server_right_after_the_run_ends_still_delivers_the_wait_reply()
    {
        using var h = new SessionHarness();
        h.Provider.Text("the answer");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var controller = new SessionController(session);
        var server = new ControlServer(session.Id, ControlTarget.ForController(controller), events);
        var control = new SessionControl(h.Paths, h.Store);
        try
        {
            var wait = control.SendAndWaitAsync(session.Id, "go", null, Timeout);
            await Wait.UntilAsync(() => !(controller.CurrentRun is null), TestContext.Current.CancellationToken);
            await controller.CurrentRun!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            server.Dispose();
            var outcome = await wait.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("finished", outcome.Outcome);
            Assert.Equal("the answer", outcome.Answer);
        }
        finally
        {
            server.Dispose();
        }
    }
}
