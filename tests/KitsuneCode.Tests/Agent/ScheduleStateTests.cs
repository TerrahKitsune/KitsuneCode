using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The schedule as session state: its rules, due times fixed once set, saving with the session, <c>/clear</c> and who may schedule.</summary>
public class ScheduleStateTests
{
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the rules
    [Fact]
    public void A_second_wake_up_replaces_the_first_and_a_loop_sits_beside_it()
    {
        var time = new FakeTime();
        var schedule = new SessionSchedule(time, []);

        Assert.Null(schedule.SetWakeUp(TimeSpan.FromSeconds(60), "look again", "the build"));
        var replaced = schedule.SetWakeUp(TimeSpan.FromSeconds(30), "look now", "the deploy");
        schedule.SetLoop(FiveMinutes, "check the logs");
        Assert.Null(schedule.WakeUp!.Due);
        schedule.ArmPending();

        Assert.Equal("the build", replaced!.Description);
        Assert.Equal("the deploy", schedule.WakeUp!.Description);
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(30), schedule.WakeUp.Due);
        Assert.Equal(2, schedule.Entries.Count);
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(30), schedule.NextDue);
    }

    [Fact]
    public void A_wake_up_leaves_when_taken_and_a_loop_stays_until_the_next_run_end_arms_it()
    {
        var time = new FakeTime();
        var schedule = new SessionSchedule(time, []);
        schedule.SetWakeUp(TimeSpan.FromSeconds(10), "look", "the build");
        schedule.SetLoop(TimeSpan.FromMinutes(1), "check");
        schedule.ArmPending();

        Assert.Null(schedule.TakeDue());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(ScheduleEntry.WakeUp, schedule.TakeDue()!.Kind);
        Assert.Null(schedule.WakeUp);

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ScheduleEntry.Loop, schedule.TakeDue()!.Kind);
        Assert.Null(schedule.Loop!.Due);
        Assert.Null(schedule.TakeDue());
        Assert.Null(schedule.NextDue);

        time.Advance(TimeSpan.FromSeconds(20));
        schedule.ArmPending();
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromMinutes(1), schedule.Loop.Due);

        time.Advance(TimeSpan.FromSeconds(20));
        schedule.ArmPending();
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(40), schedule.Loop.Due);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(86401)]
    public void A_wake_up_outside_10_seconds_to_24_hours_is_refused_with_the_range(int seconds)
    {
        var schedule = new SessionSchedule(new FakeTime(), []);

        var refused = Assert.Throws<SessionException>(() => schedule.SetWakeUp(TimeSpan.FromSeconds(seconds), "p", "d"));

        Assert.Contains("10 to 86400 seconds", refused.Message);
        Assert.Empty(schedule.Entries);
    }

    [Theory]
    [InlineData(59)]
    [InlineData(86401)]
    public void A_loop_outside_1_minute_to_24_hours_is_refused_with_the_range(int seconds)
    {
        var schedule = new SessionSchedule(new FakeTime(), []);

        var refused = Assert.Throws<SessionException>(() => schedule.SetLoop(TimeSpan.FromSeconds(seconds), "p"));

        Assert.Contains("1 minute to 24 hours", refused.Message);
    }

    [Fact]
    public void Clear_removes_everything_and_lists_what_it_removed()
    {
        var schedule = new SessionSchedule(new FakeTime(), []);
        schedule.SetWakeUp(TimeSpan.FromSeconds(60), "look", "the build");
        schedule.SetLoop(FiveMinutes, "check the logs");

        var removed = schedule.Clear();

        Assert.Equal(["wake-up: the build", "loop every 5m: check the logs"], removed.Select(e => e.Summary));
        Assert.Empty(schedule.Entries);
        Assert.Empty(schedule.Clear());
    }

    // ---- on the session
    [Fact]
    public async Task A_user_turn_moves_no_due_time()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        var set = h.Time.GetUtcNow();
        session.SetLoop(FiveMinutes, "check the logs");
        session.ScheduleWakeUp(TimeSpan.FromSeconds(600), "look again", "the build");
        h.Time.Advance(TimeSpan.FromMinutes(3));
        h.Provider.Text("hello");

        await session.RunAsync("hi", Token);

        Assert.Equal(set + FiveMinutes, session.Schedule.Single(e => !e.IsWakeUp).Due);
        Assert.Equal(set + TimeSpan.FromSeconds(600), session.Schedule.Single(e => e.IsWakeUp).Due);
        Assert.Equal(set + FiveMinutes, session.NextDue);
    }

    [Fact]
    public async Task A_user_turn_while_a_wake_up_waits_leaves_its_due_time_unchanged()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        var set = h.Time.GetUtcNow();
        session.ScheduleWakeUp(TimeSpan.FromSeconds(30), "look again", "the build");
        h.Time.Advance(TimeSpan.FromSeconds(20));
        h.Provider.Text("hello");

        await session.RunAsync("something else", Token);

        var wakeUp = Assert.Single(session.Schedule);
        Assert.Equal("the build", wakeUp.Description);
        Assert.Equal(set + TimeSpan.FromSeconds(30), wakeUp.Due);
    }

    [Fact]
    public async Task A_schedule_is_saved_with_the_session_and_reopens_with_its_due_times()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        DateTimeOffset? loopDue;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(FiveMinutes, "check the logs");
            session.ScheduleWakeUp(TimeSpan.FromSeconds(90), "look again", "the build");
            loopDue = session.Schedule.Single(e => !e.IsWakeUp).Due;
        }

        h.Time.Advance(TimeSpan.FromHours(2));
        using var reopened = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        Assert.Equal(2, reopened.Schedule.Count);
        var loop = reopened.Schedule.Single(e => !e.IsWakeUp);
        Assert.Equal(("check the logs", FiveMinutes, loopDue), (loop.Prompt, loop.Interval, loop.Due));
        var wakeUp = reopened.Schedule.Single(e => e.IsWakeUp);
        Assert.Equal(("look again", "the build", TimeSpan.FromSeconds(90)), (wakeUp.Prompt, wakeUp.Description, wakeUp.Interval));
        Assert.Equal(2, h.Store.GetSession(id)!.Schedule.Count);
    }

    [Fact]
    public async Task Clear_removes_the_schedule_with_the_conversation_and_says_what_it_removed()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), _ => { });
        session.SetLoop(FiveMinutes, "check the logs");
        session.ScheduleWakeUp(TimeSpan.FromSeconds(60), "look again", "the build");

        var result = await commands.RunAsync("clear", string.Empty, Token);
        var empty = await commands.RunAsync("clear", string.Empty, Token);

        Assert.Equal("Cleared the session. Removed from the schedule: loop every 5m: check the logs; wake-up: the build.", result.Text);
        Assert.Equal("Cleared the session.", empty.Text);
        Assert.Empty(session.Schedule);
        Assert.Empty(h.Store.GetSession(session.Id)!.Schedule);
    }

    [Fact]
    public async Task A_front_end_that_does_not_stay_open_keeps_a_saved_schedule_but_sets_nothing_and_does_not_count_it_down()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        DateTimeOffset? due;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(FiveMinutes, "check the logs");
            due = session.Schedule.Single().Due;
        }

        h.RunsScheduledTurns = false;
        using var plain = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        h.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(plain.CanSchedule);
        Assert.Throws<SessionException>(() => plain.SetLoop(FiveMinutes, "other"));
        Assert.Equal(due, Assert.Single(plain.Schedule).Due);
    }

    [Fact]
    public void A_child_session_cannot_schedule()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var parent = h.NewSession();
        using var child = AgentSession.Create(h.Services(), h.Sink, h.Folder, null, null, parent.Id);

        Assert.True(parent.CanSchedule);
        Assert.False(child.CanSchedule);
        var refused = Assert.Throws<SessionException>(() => child.ScheduleWakeUp(TimeSpan.FromSeconds(60), "p", "d"));
        Assert.Contains("child session", refused.Message);
        Assert.Throws<SessionException>(() => child.SetLoop(FiveMinutes, "p"));
    }

    [Fact]
    public async Task A_sub_agent_cannot_schedule()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        var subAgents = new List<AgentSession>();
        LoadedConfig config = null!;
        h.ToolBoxFactory = (_, session) =>
        {
            if (session.IsSubAgent)
            {
                subAgents.Add(session);
                return new ToolBox([]);
            }

            return new ToolBox([new SubAgentTool(session, config, _ => (null, null, null))]);
        };
        var services = h.Services();
        config = services.Config;
        using var session = AgentSession.Create(services, h.Sink, h.Folder, null, null);
        h.Provider.ToolCall(SubAgentTool.ToolName, JsonSerializer.Serialize(new { tasks = new[] { "look" } }));
        h.Provider.Text("looked");
        h.Provider.Text("done");

        await session.RunAsync("go", Token);

        var sub = Assert.Single(subAgents);
        Assert.False(sub.CanSchedule);
        Assert.Throws<SessionException>(() => sub.ScheduleWakeUp(TimeSpan.FromSeconds(60), "p", "d"));
    }

    [Fact]
    public void The_status_carries_the_schedule_in_json()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        session.SetLoop(FiveMinutes, "check the logs");
        session.ScheduleWakeUp(TimeSpan.FromSeconds(60), "look again", "the build");

        var json = SessionStatus.Of(session, running: false, waiting: null, pid: 1).ToJson();
        var restored = SessionStatus.FromJson(json);
        var empty = SessionStatus.FromStore(new SessionInfo { Id = "ses_1", Folder = h.Folder }, 0, false, SessionStatus.NotLive).ToJson();

        var entries = json["schedule"]!.AsArray();
        Assert.Equal(2, entries.Count);
        Assert.Equal("loop", (string?)entries[0]!["kind"]);
        Assert.Null((string?)entries[0]!["description"]);
        Assert.Equal(300, (long?)entries[0]!["interval"]);
        Assert.Equal("wakeup", (string?)entries[1]!["kind"]);
        Assert.Equal("the build", (string?)entries[1]!["description"]);
        Assert.Equal("look again", (string?)entries[1]!["prompt"]);
        Assert.Equal(60, (long?)entries[1]!["interval"]);
        Assert.Equal(KitsuneCode.Core.Timestamps.Utc(h.Time.GetUtcNow() + TimeSpan.FromSeconds(60)), (string?)entries[1]!["due"]);
        Assert.Equal([("check the logs", FiveMinutes), ("look again", TimeSpan.FromSeconds(60))], restored.Schedule!.Select(e => (e.Prompt, e.Interval)));
        Assert.Empty(empty["schedule"]!.AsArray());
    }
}
