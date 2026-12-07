using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The goal loop: worker turns and reviews until the reviewer says the goal holds, and the ways it stops or waits.</summary>
public class GoalLoopTests
{
    private const string Goal = "X works";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the verdicts
    [Fact]
    public async Task Incomplete_starts_another_turn_with_the_reviewers_reason_and_complete_ends_the_goal()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("incomplete", "one test fails"), "call-r1");
        h.Provider.Text("fixed");
        h.Provider.ToolCall("review_answer", Answer("complete", "all pass"), "call-r2");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal(("complete", ExitCode.Ok), (result.Finish, result.ExitCode));
        Assert.Null(session.Goal);
        Assert.Null(h.Store.GetSession(session.Id)!.Goal);
        var goalMessage = Assert.Single(session.Messages, m => m.Source == GoalMessage.Source);
        Assert.True(goalMessage.Synthetic);
        Assert.Equal(GoalMessage.Text(Goal, "one test fails"), goalMessage.Text);
        Assert.Equal(["goal: X works", "goal complete"], h.Sink.Of<Notice>().Select(n => n.Message));
        Assert.Equal(2, h.Sink.Of<ReviewStarted>().Count());
    }

    [Fact]
    public async Task The_whole_loop_ends_with_one_done_event_and_the_session_is_working_until_then()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("incomplete"), "call-r1");
        h.Provider.Text("fixed");
        h.Provider.ToolCall("review_answer", Answer("complete"), "call-r2");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await controller.CurrentRun!;

        var done = Assert.Single(h.Sink.Of<RunDone>());
        Assert.Equal("complete", done.Finish);
        Assert.True(done.Totals.ToolCalls >= 1);
        Assert.False(session.Working);
    }

    [Fact]
    public async Task Impossible_ends_the_goal_like_complete()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("impossible", "no way to run it"));
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("impossible", result.Finish);
        Assert.Null(session.Goal);
        Assert.Single(h.Sink.Of<RunDone>());
    }

    [Fact]
    public async Task A_review_with_no_answer_warns_and_stops_with_the_goal_kept_and_adds_no_retry_of_its_own()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.Text("hmm").Text("hmm again");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal(("no answer", ExitCode.Failure), (result.Finish, result.ExitCode));
        Assert.Equal(Goal, session.Goal);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("goal paused: the review gave no answer", StringComparison.Ordinal));
        Assert.Equal(4, h.Provider.Requests.Count);
        Assert.Single(h.Sink.Of<RunDone>());
    }

    // ---- the first round
    [Fact]
    public async Task A_first_turn_without_a_tool_call_stops_before_a_review_and_keeps_the_goal()
    {
        using var h = Harness();
        using var session = h.NewSession();
        h.Provider.Text("all done, nothing to do");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal(("paused", ExitCode.Failure), (result.Finish, result.ExitCode));
        Assert.Equal(Goal, session.Goal);
        Assert.Empty(h.Sink.Of<ReviewStarted>());
        Assert.Single(h.Provider.Requests);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("goal paused: the first turn used no tool", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_the_first_turn_after_goal_is_checked_for_a_tool_call_and_later_rounds_are_reviewed_whatever_they_did()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("incomplete"), "call-r1");
        h.Provider.Text("thinking only");
        h.Provider.ToolCall("review_answer", Answer("complete"), "call-r2");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
    }

    [Fact]
    public async Task A_prompt_on_a_goal_session_runs_the_loop_and_its_first_turn_is_not_checked_for_a_tool_call()
    {
        using var h = Harness();
        using var session = h.NewSession();
        session.SetGoal(Goal);
        h.Provider.Text("just an answer");
        h.Provider.ToolCall("review_answer", Answer("complete"));
        var controller = new SessionController(session);

        controller.Execute(new SendMessage("look at X"));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        Assert.Null(session.Goal);
        Assert.Equal("look at X", session.Messages.First().Text);
    }

    // ---- failures
    [Fact]
    public async Task A_connection_failure_is_waited_out_and_the_turn_continued_with_the_wait_doubling_each_time()
    {
        using var h = Harness();
        using var session = h.NewSession();
        for (int i = 0; i < 6; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.Connection, "no route"));
        }

        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("complete"));
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        var waits = h.Sink.Of<Notice>().Where(n => n.Message.StartsWith("connection lost", StringComparison.Ordinal)).Select(n => n.Message);
        Assert.Equal(["connection lost, retrying in 1 s", "connection lost, retrying in 2 s"], waits);
        Assert.Single(h.Sink.Of<RunDone>());
    }

    [Fact]
    public async Task The_wait_between_retries_stops_doubling_at_its_cap()
    {
        using var h = Harness();
        using var session = h.NewSession();
        int rounds = 9;
        for (int i = 0; i < 3 * rounds; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.Server, "overloaded"));
        }

        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("complete"));
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await controller.CurrentRun!;

        var seconds = h.Sink.Of<Notice>()
            .Where(n => n.Message.StartsWith("the server failed", StringComparison.Ordinal))
            .Select(n => n.Message.Split(' ')[^2])
            .ToList();
        Assert.Equal(["1", "2", "4", "8", "16", "32", "60", "60", "60"], seconds.Take(9));
    }

    [Theory]
    [InlineData(ProviderErrorKind.RateLimited)]
    [InlineData(ProviderErrorKind.Auth)]
    [InlineData(ProviderErrorKind.BadRequest)]
    public async Task A_refusal_pauses_the_goal_with_its_reason_and_keeps_it(ProviderErrorKind kind)
    {
        using var h = Harness();
        using var session = h.NewSession();
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Fail(new ProviderException(kind, "no"));
        }

        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("error", result.Finish);
        Assert.Equal(Goal, session.Goal);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message == $"goal paused: the provider refused ({kind})");
        Assert.Empty(h.Sink.Of<ReviewStarted>());
    }

    [Fact]
    public async Task A_paused_goal_is_resumed_by_continue_and_the_loop_goes_on_from_there()
    {
        using var h = Harness();
        using var session = h.NewSession();
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.RateLimited, "slow down"));
        }

        var controller = new SessionController(session);
        controller.Execute(new GoalNow(Goal));
        await controller.CurrentRun!;
        Assert.Equal(Goal, session.Goal);

        h.Provider.Text("carried on");
        h.Provider.ToolCall("review_answer", Answer("complete"));
        controller.Execute(new ContinueRun());
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        Assert.Null(session.Goal);
    }

    [Fact]
    public async Task A_review_that_fails_on_the_connection_is_waited_out_and_run_again_with_one_review_block_and_one_message()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.Connection, "no route"));
        }

        h.Provider.ToolCall("review_answer", Answer("complete"));
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        Assert.Single(h.Sink.Of<ReviewStarted>());
        Assert.Single(session.Messages, m => m.Source == ReviewMessage.Source);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message == "connection lost, retrying in 1 s");
    }

    [Fact]
    public async Task A_review_that_is_rate_limited_pauses_the_goal_as_no_answer_and_keeps_it()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.RateLimited, "slow down"));
        }

        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("no answer", result.Finish);
        Assert.Equal(Goal, session.Goal);
        Assert.DoesNotContain(h.Sink.Of<Notice>(), n => n.Message.StartsWith("connection lost", StringComparison.Ordinal));
    }

    // ---- messages while the loop runs
    [Fact]
    public async Task The_queue_stays_open_during_a_review_and_a_message_cancelled_away_is_dropped_at_the_next_run()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.Hang();
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await Wait.UntilAsync(() => h.Provider.Requests.Count == 3, Token);
        bool taken = session.TryQueueMessage("later");
        controller.Execute(new CancelRun());
        var result = await controller.CurrentRun!;

        Assert.True(taken);
        Assert.Equal("cancelled", result.Finish);
        Assert.Equal(Goal, session.Goal);
        Assert.False(session.TryQueueMessage("too late"));

        h.Provider.Text("ok");
        await session.RunAsync("next", Token);

        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message == "1 queued message from the cancelled run was not sent.");
    }

    [Fact]
    public async Task A_message_sent_between_the_turns_of_the_loop_is_taken_into_the_next_round()
    {
        using var h = Harness();
        using var session = h.NewSession();
        WorkerTurn(h);
        h.Provider.ToolCall("review_answer", Answer("incomplete", "one fails"), "call-r1");
        h.Provider.Text("fixed");
        h.Provider.ToolCall("review_answer", Answer("complete"), "call-r2");
        var controller = new SessionController(session);
        session.QueueMessage("remember the docs");

        controller.Execute(new GoalNow(Goal));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        Assert.Contains(session.Messages, m => m.Role == Role.User && m.Text == "remember the docs");
    }

    // ---- child sessions
    [Fact]
    public async Task A_child_session_has_no_goal_and_the_command_refuses_one()
    {
        using var h = Harness();
        using var child = AgentSession.Create(h.Services(), h.Sink, h.Folder, null, null, parentId: "ses_parent");
        var commands = new ConsoleCommands(child, () => false, (_, _) => Task.FromResult(ControlTarget.Started), _ => { });

        var refused = await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("goal", Goal, Token));
        var direct = Assert.Throws<SessionException>(() => child.SetGoal(Goal));
        var bare = await commands.RunAsync("goal", string.Empty, Token);

        Assert.Equal("A child session has no goal.", refused.Message);
        Assert.Equal("A child session has no goal.", direct.Message);
        Assert.Null(child.Goal);
        Assert.False(child.CanHaveGoal);
        Assert.Equal("no goal set", bare.Text);
    }

    // ---- stopping
    [Fact]
    public async Task Cancelling_ends_the_loop_and_leaves_the_goal()
    {
        using var h = Harness();
        using var session = h.NewSession();
        h.Provider.Hang();
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await Wait.UntilAsync(() => h.Provider.Requests.Count == 1, Token);
        controller.Execute(new CancelRun());
        var result = await controller.CurrentRun!;

        Assert.Equal(("cancelled", ExitCode.Cancelled), (result.Finish, result.ExitCode));
        Assert.Equal(Goal, session.Goal);
        Assert.Single(h.Sink.Of<RunDone>());
        Assert.False(session.Working);
    }

    [Fact]
    public async Task Cancelling_during_a_wait_between_retries_ends_the_loop()
    {
        using var h = Harness();
        using var session = h.NewSession();
        var waiting = new TaskCompletionSource();
        h.DelayHook = (delay, token) =>
        {
            if (delay == AgentSession.FirstRetryWait && h.Sink.Of<Notice>().Any(n => n.Message.StartsWith("connection lost", StringComparison.Ordinal)))
            {
                waiting.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            }

            return Task.CompletedTask;
        };
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Fail(new ProviderException(ProviderErrorKind.Connection, "no route"));
        }

        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        controller.Execute(new CancelRun());
        var result = await controller.CurrentRun!;

        Assert.Equal("cancelled", result.Finish);
        Assert.Equal(Goal, session.Goal);
    }

    [Fact]
    public async Task A_goal_cleared_during_a_turn_ends_the_loop_after_that_turn_without_a_review()
    {
        var gate = new GateTool();
        using var h = new SessionHarness
        {
            ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : [gate]),
        };
        using var session = h.NewSession();
        h.Provider.ToolCall("gate", "{}").Text("done");
        var controller = new SessionController(session);

        controller.Execute(new GoalNow(Goal));
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        session.SetGoal(null);
        gate.Release.SetResult();
        var result = await controller.CurrentRun!;

        Assert.Equal("stop", result.Finish);
        Assert.Empty(h.Sink.Of<ReviewStarted>());
        Assert.Equal(2, h.Provider.Requests.Count);
    }

    private static string Answer(string verdict, string reason = "ran the tests") =>
        JsonSerializer.Serialize(new { verdict, reason });

    /// <summary>A worker turn that uses a tool and then says it is done.</summary>
    private static void WorkerTurn(SessionHarness h, string done = "done")
    {
        h.Provider.ToolCall("echo", """{"text":"x"}""").Text(done);
    }

    private static SessionHarness Harness() => new()
    {
        ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : [new EchoTool()]),
    };

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }
}
