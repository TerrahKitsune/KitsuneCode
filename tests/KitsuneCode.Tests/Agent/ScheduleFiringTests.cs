using System.Text.Json;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>Scheduled turns firing: when an entry comes due, what starts the turn, the headless interactive run, and a goal that waits for a wake-up.</summary>
public class ScheduleFiringTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wake_up_fires_once_after_its_delay_with_its_synthetic_message()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        h.Provider.Text("started the build").Text("the build passed");
        await session.RunAsync("build it", Token);
        session.ScheduleWakeUp(TimeSpan.FromSeconds(30), "check the build", "the build to finish");
        h.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(session.TakeDue());

        h.Time.Advance(TimeSpan.FromSeconds(1));
        var entry = session.TakeDue()!;
        var controller = new SessionController(session);
        controller.Execute(new RunScheduled(entry));
        await controller.CurrentRun!;

        var message = session.Messages.Single(m => m.Source == ScheduledMessage.WakeUpSource);
        Assert.True(message.Synthetic);
        Assert.Equal(ScheduledMessage.Text(entry), message.Text);
        Assert.StartsWith("This is the wake-up you scheduled, waiting for: the build to finish", message.Text);
        Assert.EndsWith("check the build", message.Text);
        Assert.Empty(session.Schedule);
        h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Null(session.TakeDue());
    }

    [Fact]
    public async Task A_loop_re_arms_only_from_the_end_of_its_own_turn_and_says_it_is_the_users_loop()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        session.SetLoop(OneMinute, "check the logs");
        h.Provider.Text("logs fine").Text("hello").Text("logs still fine");

        h.Time.Advance(OneMinute);
        var entry = session.TakeDue()!;
        Assert.Null(session.TakeDue());
        await session.RunScheduledAsync(entry, Token);
        var due = h.Time.GetUtcNow() + OneMinute;
        Assert.Equal(due, Assert.Single(session.Schedule).Due);

        h.Time.Advance(TimeSpan.FromSeconds(30));
        await session.RunAsync("something else", Token);
        Assert.Equal(due, session.NextDue);

        h.Time.Advance(TimeSpan.FromSeconds(30));
        await session.RunScheduledAsync(session.TakeDue()!, Token);
        Assert.Equal(h.Time.GetUtcNow() + OneMinute, session.NextDue);

        var messages = session.Messages.Where(m => m.Source == ScheduledMessage.LoopSource).ToList();
        Assert.Equal(2, messages.Count);
        Assert.StartsWith("This comes from the user's /loop, which sends it again 1m after this turn ends.", messages[0].Text);
        Assert.Contains(h.Sink.Of<UserMessage>(), m => m.Source == ScheduledMessage.LoopSource && m.Synthetic);
    }

    [Fact]
    public async Task An_entry_that_comes_due_during_a_user_turn_fires_right_after_it_without_the_overdue_notice()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        session.SetLoop(OneMinute, "check the logs");
        var gate = new TaskCompletionSource();
        h.Provider.Paused("thinking", gate.Task, " done");

        var run = session.RunAsync("a long one", Token);
        await Wait.UntilAsync(() => h.Provider.Requests.Count == 1, Token);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        gate.SetResult();
        await run;

        Assert.Equal("check the logs", session.TakeDue()!.Prompt);
        Assert.DoesNotContain(h.Sink.Of<Notice>(), n => n.Message.StartsWith("overdue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wake_up_set_during_a_turn_counts_from_the_end_of_that_turn()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        var gate = new TaskCompletionSource();
        h.Provider.Paused("starting the build", gate.Task, " done");

        var run = session.RunAsync("build it", Token);
        await Wait.UntilAsync(() => h.Provider.Requests.Count == 1, Token);
        session.ScheduleWakeUp(TimeSpan.FromSeconds(30), "check the build", "the build to finish");
        h.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(session.NextDue);
        gate.SetResult();
        await run;

        Assert.Equal(h.Time.GetUtcNow() + TimeSpan.FromSeconds(30), session.NextDue);
    }

    [Fact]
    public async Task An_entry_that_came_due_while_the_session_was_closed_fires_once_on_reopen_with_a_notice()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(OneMinute, "check the logs");
        }

        h.Time.Advance(TimeSpan.FromHours(3));
        using var reopened = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        var entry = reopened.TakeDue();

        Assert.Equal("check the logs", entry!.Prompt);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("overdue loop every 1m: check the logs (was due ", StringComparison.Ordinal) && n.Message.EndsWith("), running now", StringComparison.Ordinal));
        Assert.Null(reopened.TakeDue());
    }

    [Fact]
    public async Task A_loop_whose_turn_never_ended_fires_once_on_reopen_with_a_notice()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(OneMinute, "check the logs");
            h.Time.Advance(OneMinute);
            Assert.NotNull(session.TakeDue());
        }

        h.Time.Advance(TimeSpan.FromHours(3));
        using var reopened = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        Assert.Equal(h.Time.GetUtcNow(), reopened.NextDue);
        Assert.Equal("check the logs", reopened.TakeDue()!.Prompt);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("overdue loop every 1m: check the logs (was due ", StringComparison.Ordinal));
        Assert.Null(reopened.TakeDue());
    }

    [Fact]
    public async Task A_plain_run_never_takes_a_due_entry()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(OneMinute, "check the logs");
        }

        h.Time.Advance(TimeSpan.FromHours(1));
        h.RunsScheduledTurns = false;
        using var plain = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        Assert.Null(plain.TakeDue());
        Assert.Single(plain.Schedule);
    }

    // ---- kc run --cli-interactive
    [Fact]
    public async Task The_interactive_run_fires_a_due_entry_while_idle()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        h.Provider.Text("woke up");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        session.ScheduleWakeUp(TimeSpan.FromSeconds(10), "check the build", "the build to finish");
        using var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);

        h.Time.Advance(TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => h.Sink.Of<RunDone>().Any(), Token);

        Assert.Contains("check the build", h.Provider.Requests.Single().Messages[^1].Text);
        Assert.Empty(session.Schedule);
        await control.EndAsync(session.Id, Token);
        await running.WaitAsync(Patience, Token);
    }

    [Fact]
    public async Task The_idle_timeout_waits_while_something_is_scheduled_and_counts_from_when_the_schedule_became_empty()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        session.SetLoop(TimeSpan.FromHours(1), "check the logs");
        var idle = TimeSpan.FromMilliseconds(500);
        using var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), idle);
        var running = run.RunAsync(string.Empty, "startup");

        await Task.Delay(TimeSpan.FromSeconds(1.5), Token);
        Assert.False(running.IsCompleted);

        var cleared = DateTime.UtcNow;
        session.ClearSchedule();
        await running.WaitAsync(Patience, Token);

        Assert.True(DateTime.UtcNow - cleared >= idle);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Idle for", StringComparison.Ordinal));
    }

    // ---- a goal waiting for a wake-up
    [Fact]
    public async Task A_goal_turn_that_leaves_a_wake_up_ends_scheduled_without_a_review_and_the_next_worker_turn_without_one_is_reviewed()
    {
        using var h = new SessionHarness
        {
            RunsScheduledTurns = true,
            ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : [new WaitTool(session), new EchoTool()]),
        };
        using var session = h.NewSession();
        h.Provider.ToolCall("wait", "{}").Text("waiting for the build");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow("the build passes"));
        var first = await controller.CurrentRun!;

        Assert.Equal(("scheduled", ExitCode.Scheduled), (first.Finish, first.ExitCode));
        Assert.Equal("the build passes", session.Goal);
        Assert.Empty(h.Sink.Of<ReviewStarted>());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message == "goal waits for the wake-up: the build to finish");
        Assert.Equal("scheduled", Assert.Single(h.Sink.Of<RunDone>()).Finish);
        Assert.False(session.Working);

        h.Provider.ToolCall("echo", """{"text":"x"}""").Text("the build passed");
        h.Provider.ToolCall("review_answer", JsonSerializer.Serialize(new { verdict = "complete", reason = "it passed" }), "call-r1");
        h.Time.Advance(TimeSpan.FromSeconds(30));
        controller.Execute(new RunScheduled(session.TakeDue()!));
        var second = await controller.CurrentRun!;

        Assert.Equal("complete", second.Finish);
        Assert.Single(h.Sink.Of<ReviewStarted>());
        Assert.Null(session.Goal);
        Assert.Contains(session.Messages, m => m.Source == ScheduledMessage.WakeUpSource && m.Role == Role.User);
    }

    /// <summary>Stands in for the model's wake-up tool: schedules "check the build" 30 s after the turn.</summary>
    private sealed class WaitTool(AgentSession session) : ITool
    {
        public string Name => "wait";
        public string Description => "Waits for the build.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            session.ScheduleWakeUp(TimeSpan.FromSeconds(30), "check the build", "the build to finish");
            return Task.FromResult(new ToolResult("scheduled"));
        }
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }
}
