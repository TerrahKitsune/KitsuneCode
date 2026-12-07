using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>review</c> command: the console command, the run it starts and how the answer is reported.</summary>
public class ReviewCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the console command
    [Fact]
    public async Task Review_starts_a_run_with_the_text_through_the_front_end_and_is_reported_as_a_command()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);

        var result = await commands.RunAsync("/Review", "  the tests pass  ", Token);

        Assert.Equal(new ReviewNow("the tests pass"), Assert.Single(started));
        Assert.Equal(ControlTarget.Started, result.Delivery);
        var ran = Assert.Single(h.Sink.Of<CommandRan>());
        Assert.Equal(("review", "the tests pass"), (ran.Name, ran.Argument));
    }

    [Fact]
    public async Task Review_is_refused_without_text_and_while_a_run_is_going_and_starts_nothing()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var idle = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);
        var busy = new ConsoleCommands(session, () => true, (_, _) => Task.FromResult(ControlTarget.Started), started.Add);

        var noText = await Assert.ThrowsAsync<SessionException>(() => idle.RunAsync("review", "   ", Token));
        var running = await Assert.ThrowsAsync<SessionException>(() => busy.RunAsync("review", "the tests pass", Token));

        Assert.Equal("review needs the text to check.", noText.Message);
        Assert.Equal(ConsoleCommands.RunInProgress, running.Message);
        Assert.Empty(started);
        Assert.Empty(h.Sink.Of<CommandRan>());
    }

    [Fact]
    public void Review_is_a_built_in_command_that_starts_a_run()
    {
        Assert.True(ConsoleCommands.IsBuiltIn("/review"));
        Assert.True(ConsoleCommands.StartsRun("review"));
    }

    // ---- the run
    [Theory]
    [InlineData("complete", ExitCode.Ok)]
    [InlineData("incomplete", ExitCode.Ok)]
    [InlineData("impossible", ExitCode.Ok)]
    public async Task A_review_run_finishes_as_the_verdict_with_its_reason_and_puts_its_answer_into_the_conversation(string verdict, int exit)
    {
        using var h = Harness();
        h.Provider.Text("built it");
        using var session = h.NewSession();
        await session.RunAsync("build X", Token);
        int before = session.Messages.Count;
        h.Provider.ToolCall("review_answer", JsonSerializer.Serialize(new { verdict, reason = "ran the tests" }));
        var controller = new SessionController(session);

        controller.Execute(new ReviewNow("X works"));
        var result = await controller.CurrentRun!;

        Assert.Equal((verdict, exit), (result.Finish, result.ExitCode));
        Assert.Empty(h.Sink.Of<Notice>());
        var started = Assert.Single(h.Sink.Of<ReviewStarted>());
        Assert.Equal("X works", started.Text);
        Assert.StartsWith(AgentSession.ReviewIdPrefix, started.ReviewId);
        Assert.Equal(verdict, h.Sink.Of<RunDone>().Last().Finish);
        var added = Assert.Single(session.Messages.Skip(before));
        Assert.Equal((Role.User, true, "review", $"Review of \"X works\": {verdict}: ran the tests"), (added.Role, added.Synthetic, added.Source, added.Text));
        Assert.Equal(added.Text, h.Sink.Of<UserMessage>().Last().Text);
        Assert.False(session.Working);
    }

    [Fact]
    public async Task A_reviewer_that_never_answers_finishes_as_no_answer_and_the_message_says_the_model_failed_and_shows_its_last_text()
    {
        using var h = Harness();
        using var session = h.NewSession();
        h.Provider.Text("It looks fine to me").Text("Yes, fine");
        var controller = new SessionController(session);

        controller.Execute(new ReviewNow("X works"));
        var result = await controller.CurrentRun!;

        Assert.Equal(("no answer", ExitCode.Failure), (result.Finish, result.ExitCode));
        Assert.Empty(h.Sink.Of<Notice>());
        string message = session.Messages.Single().Text;
        Assert.StartsWith("Review of \"X works\": no answer: the model failed to answer: ", message);
        Assert.EndsWith("Its last text:\nYes, fine", message);
    }

    [Fact]
    public async Task A_cancelled_review_run_finishes_as_cancelled_and_adds_nothing()
    {
        using var h = Harness();
        using var session = h.NewSession();
        h.Provider.Hang();
        var controller = new SessionController(session);

        controller.Execute(new ReviewNow("X works"));
        await Wait.UntilAsync(() => h.Provider.Requests.Count == 1, Token);
        controller.Execute(new CancelRun());
        var result = await controller.CurrentRun!;

        Assert.Equal(("cancelled", ExitCode.Cancelled), (result.Finish, result.ExitCode));
        Assert.Empty(h.Sink.Of<Notice>());
        Assert.Empty(session.Messages);
        Assert.Single(h.Sink.Of<ReviewStarted>());
    }

    [Fact]
    public async Task The_answer_is_part_of_the_conversation_the_next_prompt_sees_and_undo_takes_back_with_its_turn()
    {
        using var h = Harness();
        h.Provider.Text("built it");
        using var session = h.NewSession();
        await session.RunAsync("build X", Token);
        h.Provider.ToolCall("review_answer", """{"verdict":"incomplete","reason":"one test fails"}""");
        var controller = new SessionController(session);
        controller.Execute(new ReviewNow("X works"));
        await controller.CurrentRun!;

        h.Provider.Text("fixing");
        await session.RunAsync("go on", Token);

        var seen = h.Provider.Requests[^1].Messages;
        Assert.Contains(seen, m => m.Role == Role.User && m.Synthetic && m.Text == "Review of \"X works\": incomplete: one test fails");
        Assert.Equal(["build X", "built it"], session.Messages.Take(2).Select(m => m.Text));

        session.UndoLastTurn();
        Assert.Equal(["build X", "built it", "Review of \"X works\": incomplete: one test fails"], session.Messages.Select(m => m.Text));
        session.UndoLastTurn();
        Assert.Empty(session.Messages);
    }

    // ---- the message
    [Theory]
    [InlineData(ReviewVerdict.Complete, "all good")]
    [InlineData(ReviewVerdict.Incomplete, "one test: fails")]
    [InlineData(ReviewVerdict.Impossible, "no tool: for it")]
    public void The_message_reads_back_as_the_text_the_verdict_and_the_reason(ReviewVerdict verdict, string reason)
    {
        string text = ReviewMessage.Text("the \"fix\" works", new ReviewResult(verdict, reason));

        Assert.True(ReviewMessage.TryRead(text, out string reviewText, out var read, out string readReason));
        Assert.Equal(("the \"fix\" works", verdict, reason), (reviewText, read, readReason));
    }

    [Fact]
    public void A_no_answer_message_says_the_model_failed_to_answer_and_reads_back_as_no_answer()
    {
        string text = ReviewMessage.Text("X works", new ReviewResult(ReviewVerdict.NoAnswer, "it stopped", "fine"));

        Assert.Equal("Review of \"X works\": no answer: the model failed to answer: it stopped.\nIts last text:\nfine", text);
        Assert.True(ReviewMessage.TryRead(text, out _, out var verdict, out _));
        Assert.Equal(ReviewVerdict.NoAnswer, verdict);
        Assert.False(ReviewMessage.TryRead("(review) something else", out _, out _, out _));
    }

    // ---- the block in the window's transcript
    [Fact]
    public void The_review_block_runs_with_its_steps_and_ends_with_the_verdict_and_the_reason()
    {
        var blocks = new List<KitsuneCode.Cli.Ui.Block>();
        var builder = new KitsuneCode.Cli.Ui.TranscriptBuilder(blocks);

        builder.Apply(new ReviewStarted("review_1", "the tests pass"));
        var block = blocks.Single();
        Assert.Equal(("review  the tests pass", "running…", "the tests pass"), (block.Title, block.Status, block.Body.ToString()));
        Assert.True(block.Collapsible);
        builder.Apply(new SubAgentProgress("review_1", 3, 2, false));
        Assert.Equal("running… 3 steps", block.Status);

        builder.Apply(new UserMessage(ReviewMessage.Text("the tests pass", new ReviewResult(ReviewVerdict.Incomplete, "one fails")), [], true, "review"));

        Assert.Single(blocks);
        Assert.Equal("incomplete", block.Status);
        Assert.Equal("the tests pass\n── result ──\none fails", block.Body.ToString());
        Assert.False(builder.Apply(new SubAgentProgress("review_1", 9, 9, false))); // a late event doesn't bring "running" back
    }

    [Fact]
    public void A_cancelled_review_block_says_so_and_a_restored_answer_draws_the_same_block_collapsed()
    {
        var blocks = new List<KitsuneCode.Cli.Ui.Block>();
        var builder = new KitsuneCode.Cli.Ui.TranscriptBuilder(blocks);
        builder.Apply(new ReviewStarted("review_1", "the tests pass"));

        Assert.True(builder.Apply(new RunDone("cancelled", ExitCode.Cancelled, new RunTotals(0, 0, 0, 0, 0, null, 0))));
        Assert.Equal("cancelled", blocks.Single().Status);

        var restored = new List<KitsuneCode.Cli.Ui.Block>();
        var message = new Message
        {
            SessionId = "s", Role = Role.User, AgentHash = string.Empty, Model = new ModelRef("m", "p", "m"), Synthetic = true, Source = "review",
            Parts = { new TextPart { Text = ReviewMessage.Text("the tests pass", new ReviewResult(ReviewVerdict.Complete, "all pass")) } },
        };
        new KitsuneCode.Cli.Ui.TranscriptBuilder(restored).Restore([message]);

        var block = Assert.Single(restored);
        Assert.Equal((KitsuneCode.Cli.Ui.BlockKind.Tool, "review  the tests pass", "complete", false), (block.Kind, block.Title, block.Status, block.Expanded));
        Assert.Equal("the tests pass\n── result ──\nall pass", block.Body.ToString());
    }

    // ---- over the control pipe
    [Fact]
    public async Task Over_the_pipe_a_review_is_waited_for_and_its_answer_arrives_as_a_user_event_with_source_review()
    {
        using var h = Harness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var controller = new SessionController(session);
        using var server = new ControlServer(session.Id, ControlTarget.ForController(controller, new PendingInput()), events);
        var control = new SessionControl(h.Paths, h.Store);
        h.Provider.ToolCall("review_answer", """{"verdict":"incomplete","reason":"one test fails"}""");

        var lines = new List<string>();
        Task OnLine(string line)
        {
            lines.Add(line);
            return Task.CompletedTask;
        }

        var outcome = await control.CommandAndFollowAsync(session.Id, "review", "X works", TimeSpan.FromSeconds(30), OnLine, Token);

        Assert.Equal("incomplete", outcome!.Done!["finish"]!.GetValue<string>());
        Assert.Contains(lines, l => l.Contains("\"type\":\"command\"") && l.Contains("\"name\":\"review\""));
        Assert.Contains(lines, l => l.Contains("\"type\":\"review_started\"") && l.Contains("\"text\":\"X works\""));
        Assert.Contains(lines, l => l.Contains("\"type\":\"user\"") && l.Contains("\"source\":\"review\"") && l.Contains("incomplete: one test fails"));
        Assert.DoesNotContain(lines, l => l.Contains("\"type\":\"notice\""));
    }

    /// <summary>A harness whose reviewer has only its answer tool, so the scripted model can answer.</summary>
    private static SessionHarness Harness() => new()
    {
        ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : []),
    };
}
