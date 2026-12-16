using System.Text.Json.Nodes;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>loop</c> command, its refusals with a goal, and how the schedule shows: <c>kc status</c>, <c>kc sessions</c>, the transcript and the countdown.</summary>
public class LoopCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the interval
    [Theory]
    [InlineData("5", 300)]
    [InlineData("30s", 30)]
    [InlineData("5m", 300)]
    [InlineData("1h", 3600)]
    [InlineData("1h30m", 5400)]
    public void An_interval_is_minutes_as_a_bare_number_or_a_duration(string text, int seconds)
    {
        Assert.True(ConsoleCommands.TryParseInterval(text, out var interval));
        Assert.Equal(TimeSpan.FromSeconds(seconds), interval);
    }

    [Theory]
    [InlineData("five")]
    [InlineData("-5")]
    [InlineData("5x")]
    public void Anything_else_is_not_an_interval(string text)
    {
        Assert.False(ConsoleCommands.TryParseInterval(text, out _));
    }

    // ---- the command
    [Fact]
    public async Task Loop_sets_the_loop_and_a_second_replaces_it_and_says_so()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        var commands = Commands(session);

        var first = await commands.RunAsync("/loop", "5 check the logs", Token);
        var second = await commands.RunAsync("loop", "1h look at the queue", Token);

        Assert.Equal("Loop: \"check the logs\" in 5m, then 5m after each turn it starts.", first.Text);
        Assert.Equal("Loop: \"look at the queue\" in 1h, then 1h after each turn it starts. It replaces the loop every 5m: check the logs.", second.Text);
        var loop = Assert.Single(session.Schedule);
        Assert.Equal(("look at the queue", TimeSpan.FromHours(1)), (loop.Prompt, loop.Interval));
        Assert.Equal(("loop", "1h look at the queue"), (h.Sink.Of<CommandRan>().Last().Name, h.Sink.Of<CommandRan>().Last().Argument));
    }

    [Theory]
    [InlineData("30s check")]
    [InlineData("0 check")]
    [InlineData("25h check")]
    public async Task An_interval_outside_1_minute_to_24_hours_is_refused_with_the_range(string argument)
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();

        var refused = await Assert.ThrowsAsync<SessionException>(() => Commands(session).RunAsync("loop", argument, Token));

        Assert.Contains("from 1 minute to 24 hours", refused.Message);
        Assert.Empty(session.Schedule);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("soon check")]
    public async Task A_missing_prompt_or_a_bad_interval_gets_the_usage(string argument)
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();

        var refused = await Assert.ThrowsAsync<SessionException>(() => Commands(session).RunAsync("loop", argument, Token));

        Assert.Equal(ConsoleCommands.LoopUsage, refused.Message);
    }

    [Fact]
    public async Task Loop_alone_clears_the_schedule_and_lists_what_it_removed_even_during_a_turn()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        session.SetLoop(TimeSpan.FromMinutes(5), "check the logs");
        session.ScheduleWakeUp(TimeSpan.FromSeconds(60), "look", "the build");
        var busy = new ConsoleCommands(session, () => true, (_, _) => Task.FromResult(ControlTarget.Started), _ => { });

        var cleared = await busy.RunAsync("loop", string.Empty, Token);
        var nothing = await busy.RunAsync("loop", string.Empty, Token);

        Assert.Equal("Removed from the schedule: loop every 5m: check the logs; wake-up: the build.", cleared.Text);
        Assert.Equal("Nothing is scheduled.", nothing.Text);
        Assert.Empty(session.Schedule);
    }

    [Fact]
    public async Task Loop_is_refused_where_nothing_ticks()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();

        var refused = await Assert.ThrowsAsync<SessionException>(() => Commands(session).RunAsync("loop", "5 check", Token));

        Assert.Contains("kc run --cli-interactive", refused.Message);
    }

    [Fact]
    public async Task A_loop_is_refused_on_a_session_with_a_goal_and_a_goal_on_a_session_with_a_loop()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var withGoal = h.NewSession();
        withGoal.SetGoal("X works");
        using var withLoop = h.NewSession();
        withLoop.SetLoop(TimeSpan.FromMinutes(5), "check the logs");
        var started = new List<SessionCommand>();

        var noLoop = await Assert.ThrowsAsync<SessionException>(() => Commands(withGoal).RunAsync("loop", "5 check", Token));
        var noGoal = await Assert.ThrowsAsync<SessionException>(() => Commands(withLoop, started).RunAsync("goal", "X works", Token));

        Assert.Contains("remove the goal first", noLoop.Message);
        Assert.Empty(withGoal.Schedule);
        Assert.Contains("clear the loop first", noGoal.Message);
        Assert.Empty(started);
        Assert.Null(withLoop.Goal);
    }

    [Fact]
    public async Task A_wake_up_does_not_stop_a_goal()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        using var session = h.NewSession();
        session.ScheduleWakeUp(TimeSpan.FromSeconds(60), "look", "the build");
        var started = new List<SessionCommand>();

        await Commands(session, started).RunAsync("goal", "X works", Token);

        Assert.Equal(new GoalNow("X works"), Assert.Single(started));
    }

    [Fact]
    public void Loop_is_a_built_in_command_that_starts_no_run()
    {
        Assert.True(ConsoleCommands.IsBuiltIn("/loop"));
        Assert.False(ConsoleCommands.StartsRun("loop"));
    }

    // ---- how it shows
    [Fact]
    public async Task Kc_status_prints_a_line_per_entry_and_kc_sessions_json_has_the_schedule()
    {
        using var h = new SessionHarness { RunsScheduledTurns = true };
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            h.Provider.Text("hello");
            await session.RunAsync("hi", Token);
            session.SetLoop(TimeSpan.FromMinutes(5), "check the logs");
            session.ScheduleWakeUp(TimeSpan.FromSeconds(60), "look", "the build to finish");
            var text = new StringWriter();

            KitsuneCode.Cli.Commands.ControlCommands.PrintStatus(text, SessionStatus.Of(session, running: false, waiting: null, pid: 1));

            string[] lines = text.ToString().ReplaceLineEndings("\n").Split('\n');
            Assert.Contains(lines, l => l.StartsWith("  schedule: ", StringComparison.Ordinal) && l.EndsWith("  loop every 5m: check the logs", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("  schedule: ", StringComparison.Ordinal) && l.EndsWith("  wake-up: the build to finish", StringComparison.Ordinal));
        }

        var listed = (JsonArray)new SessionControl(h.Paths, h.Store).ListJson(h.Folder)["sessions"]!;
        var schedule = listed.Single(s => (string?)s!["id"] == id)!["schedule"]!.AsArray();
        Assert.Equal(["loop", "wakeup"], schedule.Select(e => (string?)e!["kind"]));
    }

    [Fact]
    public void The_transcript_marks_the_message_of_a_scheduled_turn_live_and_when_restored()
    {
        var wakeUp = new ScheduleEntry(ScheduleEntry.WakeUp, "check the build", "the build to finish", TimeSpan.FromSeconds(60), null);
        var loop = new ScheduleEntry(ScheduleEntry.Loop, "check the logs\nand say what changed", null, TimeSpan.FromMinutes(5), null);
        var live = new List<Block>();
        var builder = new TranscriptBuilder(live);

        builder.Apply(new UserMessage(ScheduledMessage.Text(wakeUp), [], true, ScheduledMessage.WakeUpSource));
        builder.Apply(new UserMessage(ScheduledMessage.Text(loop), [], true, ScheduledMessage.LoopSource));
        var restored = new List<Block>();
        new TranscriptBuilder(restored).Restore(
        [
            Stored(ScheduledMessage.Text(wakeUp), ScheduledMessage.WakeUpSource),
            Stored(ScheduledMessage.Text(loop), ScheduledMessage.LoopSource),
        ]);

        string[] marked = ["⏰ wake-up: the build to finish", "⏰ loop: check the logs"];
        Assert.Equal(marked, live.Where(b => b.Kind == BlockKind.User).Select(b => b.Body.ToString()));
        Assert.Equal(marked, restored.Where(b => b.Kind == BlockKind.User).Select(b => b.Body.ToString()));
    }

    [Fact]
    public void The_countdown_names_what_it_waits_for_and_the_time_left()
    {
        var wakeUp = new ScheduleEntry(ScheduleEntry.WakeUp, "check", "the build to finish", TimeSpan.FromMinutes(5), null);
        var loop = new ScheduleEntry(ScheduleEntry.Loop, "check the logs", null, TimeSpan.FromHours(2), null);

        Assert.Equal("waiting for the build to finish · 4:12", ChatWindow.Countdown(wakeUp, new TimeSpan(0, 4, 12)));
        Assert.Equal("loop: check the logs · 1:02:03", ChatWindow.Countdown(loop, new TimeSpan(1, 2, 3)));
    }

    private static Message Stored(string text, string source) => new()
    {
        SessionId = "ses_1",
        AgentHash = "abc",
        Model = new ModelRef("local", "llama", "local"),
        Role = Role.User,
        Synthetic = true,
        Source = source,
        Parts = { new TextPart { Text = text } },
    };

    private static ConsoleCommands Commands(AgentSession session, List<SessionCommand>? started = null) =>
        new(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), c => started?.Add(c));
}
