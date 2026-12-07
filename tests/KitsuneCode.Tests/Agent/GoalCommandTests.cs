using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>goal</c> command: the console command, <c>/clear</c> and what <c>kc wait</c> and <c>kc events</c> see of the loop.</summary>
public class GoalCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the console command
    [Fact]
    public async Task Goal_with_text_starts_the_loop_through_the_front_end_and_is_reported_as_a_command()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);

        var result = await commands.RunAsync("/Goal", "  X works  ", Token);

        Assert.Equal(new GoalNow("X works"), Assert.Single(started));
        Assert.Equal(ControlTarget.Started, result.Delivery);
        var ran = Assert.Single(h.Sink.Of<CommandRan>());
        Assert.Equal(("goal", "X works"), (ran.Name, ran.Argument));
    }

    [Fact]
    public async Task Goal_with_text_is_refused_while_a_run_is_going_and_starts_nothing()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var busy = new ConsoleCommands(session, () => true, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);

        var refused = await Assert.ThrowsAsync<SessionException>(() => busy.RunAsync("goal", "X works", Token));

        Assert.Equal(ConsoleCommands.RunInProgress, refused.Message);
        Assert.Empty(started);
        Assert.Null(session.Goal);
    }

    [Fact]
    public async Task Goal_alone_removes_the_goal_even_during_a_run_and_without_one_says_so()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);
        var busy = new ConsoleCommands(session, () => true, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);

        var none = await commands.RunAsync("goal", string.Empty, Token);
        session.SetGoal("X works");
        var removed = await busy.RunAsync("goal", string.Empty, Token);

        Assert.Equal("no goal set", none.Text);
        Assert.Equal("goal removed", removed.Text);
        Assert.Null(removed.Delivery);
        Assert.Null(session.Goal);
        Assert.Empty(started);
    }

    [Fact]
    public void Goal_is_a_built_in_command_that_starts_a_run()
    {
        Assert.True(ConsoleCommands.IsBuiltIn("/goal"));
        Assert.True(ConsoleCommands.StartsRun("goal"));
    }

    [Fact]
    public async Task Clear_removes_the_goal_with_the_conversation_and_other_session_commands_leave_it()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), _ => { });
        session.SetGoal("X works");

        await commands.RunAsync("title", "a title", Token);
        Assert.Equal("X works", session.Goal);
        var cleared = await commands.RunAsync("clear", string.Empty, Token);

        Assert.Null(session.Goal);
        Assert.Null(h.Store.GetSession(session.Id)!.Goal);
        Assert.Contains("goal is removed", cleared.Text, StringComparison.Ordinal);
    }

    // ---- what a waiter sees
    [Fact]
    public async Task Waiting_for_a_goal_ends_when_the_loop_does_not_at_the_end_of_each_turn_or_review()
    {
        using var h = Harness();
        using var session = NewControlled(h, out var events, out var controller, out var server);
        using var control = server;
        var access = new SessionControl(h.Paths, h.Store);
        h.Provider.ToolCall("echo", """{"text":"x"}""").Text("done");
        h.Provider.ToolCall("review_answer", """{"verdict":"incomplete","reason":"one fails"}""", "call-r1");
        h.Provider.Text("fixed");
        h.Provider.ToolCall("review_answer", """{"verdict":"complete","reason":"all pass"}""", "call-r2");

        var lines = new List<string>();
        Task OnLine(string line)
        {
            lines.Add(line);
            return Task.CompletedTask;
        }

        var outcome = await access.CommandAndFollowAsync(session.Id, "goal", "X works", TimeSpan.FromSeconds(30), OnLine, Token);

        Assert.Equal("complete", outcome!.Done!["finish"]!.GetValue<string>());
        Assert.Single(lines, l => l.Contains("\"type\":\"done\"", StringComparison.Ordinal) && !l.Contains("\"outcome\"", StringComparison.Ordinal));
        Assert.Equal(2, lines.Count(l => l.Contains("\"type\":\"review_started\"", StringComparison.Ordinal)));
        Assert.Contains(lines, l => l.Contains("\"source\":\"goal\"", StringComparison.Ordinal));
        Assert.Null(session.Goal);
    }

    [Fact]
    public async Task Goal_alone_with_wait_returns_at_once_instead_of_waiting_for_a_run_that_is_not_coming()
    {
        using var h = Harness();
        using var session = NewControlled(h, out _, out _, out var server);
        using var control = server;
        var access = new SessionControl(h.Paths, h.Store);

        var outcome = await access.CommandAndWaitAsync(session.Id, "goal", string.Empty, TimeSpan.FromSeconds(10), Token);

        Assert.Equal("finished", outcome.Outcome);
    }

    [Fact]
    public async Task A_paused_goal_ends_the_wait_with_the_goal_still_on_the_session()
    {
        using var h = Harness();
        using var session = NewControlled(h, out _, out _, out var server);
        using var control = server;
        var access = new SessionControl(h.Paths, h.Store);
        h.Provider.Text("nothing to do here");

        var outcome = await access.CommandAndWaitAsync(session.Id, "goal", "X works", TimeSpan.FromSeconds(30), Token);

        Assert.Equal("finished", outcome.Outcome);
        Assert.Equal("paused", outcome.Done!["finish"]!.GetValue<string>());
        Assert.Equal("X works", session.Goal);
        Assert.Equal("X works", (await access.StatusAsync(session.Id, Token)).Goal);
    }

    private static SessionHarness Harness() => new()
    {
        ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : [new EchoTool()]),
    };

    private static AgentSession NewControlled(SessionHarness h, out EventBroadcaster events, out SessionController controller, out ControlServer server)
    {
        events = new EventBroadcaster(h.Sink);
        var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        controller = new SessionController(session);
        server = new ControlServer(session.Id, ControlTarget.ForController(controller, new PendingInput()), events);
        return session;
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
