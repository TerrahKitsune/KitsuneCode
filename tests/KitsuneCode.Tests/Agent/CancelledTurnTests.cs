using System.Text.Json;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>What a message sent while a cancelled turn is still ending does, in a headless interactive run.</summary>
public class CancelledTurnTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_message_sent_with_send_wait_after_a_cancel_starts_the_next_turn_and_returns_its_result()
    {
        using var h = new SessionHarness();
        var stubborn = new StubbornTool();
        h.Tools.Add(stubborn);
        h.Provider.ToolCall("stubborn", "{}").Text("answer to the second message");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync("first", "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await stubborn.Entered.Task.WaitAsync(Patience, Token);

        await control.CancelAsync(session.Id, Token);
        var sent = control.SendAndWaitAsync(session.Id, "second", null, Token);
        await Task.Delay(300, Token);
        stubborn.Release.SetResult();

        var outcome = await sent.WaitAsync(Patience, Token);
        Assert.Equal(("answer to the second message", ControlTarget.Queued), (outcome.Answer, outcome.SendResult));
        Assert.Contains("second", h.Provider.Requests[^1].Messages.Select(m => m.Text));
        await control.EndAsync(session.Id, Token);
        await running.WaitAsync(Patience, Token);
    }

    [Fact]
    public async Task A_message_queued_while_a_turn_is_being_cancelled_is_not_dropped()
    {
        using var h = new SessionHarness();
        var stubborn = new StubbornTool();
        h.Tools.Add(stubborn);
        h.Provider.ToolCall("stubborn", "{}").Text("handled");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync("first", "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await stubborn.Entered.Task.WaitAsync(Patience, Token);

        await control.CancelAsync(session.Id, Token);
        Assert.Equal(ControlTarget.Queued, await control.SendAsync(session.Id, "after the stop", Token));
        stubborn.Release.SetResult();

        await Wait.UntilAsync(() => h.Provider.Requests.Count >= 2, Token);
        Assert.Contains("after the stop", h.Provider.Requests[1].Messages.Select(m => m.Text));
        await control.EndAsync(session.Id, Token);
        await running.WaitAsync(Patience, Token);
    }

    /// <summary>A tool that keeps running after its turn was cancelled, until the test lets it go: the turn is then cancelled but not over.</summary>
    private sealed class StubbornTool : ITool
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "stubborn";
        public string Description => "Ignores a cancel until released.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            return new ToolResult("released");
        }
    }
}
