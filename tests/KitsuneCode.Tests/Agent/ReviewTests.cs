using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A review: an in-process reviewer that judges the session's work and answers through <c>review_answer</c>.</summary>
public class ReviewTests
{
    private const string Worker = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "list": "allow", "glob": "allow", "grep": "allow", "write": "allow", "edit": "allow", "bash": "ask", "question": "allow", "subagent": "allow" }
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the answer
    [Theory]
    [InlineData("complete", ReviewVerdict.Complete)]
    [InlineData("incomplete", ReviewVerdict.Incomplete)]
    [InlineData("impossible", ReviewVerdict.Impossible)]
    public async Task The_reviewers_answer_is_the_result_and_ends_its_run(string verdict, ReviewVerdict expected)
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Answer(verdict, "looked at it");

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(new ReviewResult(expected, "looked at it"), result);
        Assert.Equal(verdict, result.VerdictName);
        Assert.Equal(2, rig.Provider.Requests.Count); // the build, and the one review step: no model call after the answer
    }

    [Fact]
    public async Task A_reviewer_that_stops_without_answering_is_asked_once_more_and_may_answer_then()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.Text("I think it is fine");
        rig.Answer("complete", "fine indeed");

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(new ReviewResult(ReviewVerdict.Complete, "fine indeed"), result);
        var nudged = rig.Provider.Requests[^1].Messages.Last();
        Assert.True(nudged.Synthetic);
        Assert.Equal(AgentSession.ReviewNudge, nudged.Text);
    }

    [Fact]
    public async Task A_reviewer_that_still_does_not_answer_after_one_nudge_gives_no_answer_with_its_last_text()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.Text("I think it is fine");
        rig.Provider.Text("really, fine");

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(ReviewVerdict.NoAnswer, result.Verdict);
        Assert.Equal("no answer", result.VerdictName);
        Assert.Contains("review_answer", result.Reason);
        Assert.Equal("really, fine", result.LastText);
        Assert.Equal(3, rig.Provider.Requests.Count); // the build, the review, the one nudge
    }

    [Fact]
    public async Task A_verdict_that_is_not_one_of_the_three_is_refused_and_the_reviewer_can_answer_again()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Answer("fine", "looks fine");
        rig.Answer("incomplete", "one test fails");

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(new ReviewResult(ReviewVerdict.Incomplete, "one test fails"), result);
        var refused = rig.ReviewerMessages().SelectMany(m => m.ToolCalls).First();
        Assert.Equal(ToolStatus.Error, refused.Status);
        Assert.Contains("complete, incomplete, impossible", refused.Output);
    }

    [Fact]
    public async Task A_second_answer_in_the_same_step_does_not_replace_the_first()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.Reply(
            new ToolCallBegun(0, "a1", "review_answer"),
            new ToolCallArguments(0, """{"verdict":"complete","reason":"first"}"""),
            new ToolCallBegun(1, "a2", "review_answer"),
            new ToolCallArguments(1, """{"verdict":"incomplete","reason":"second"}"""),
            new CallFinished("tool_calls", new ProviderUsage(100, 10, 5, null, null, null)));

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(new ReviewResult(ReviewVerdict.Complete, "first"), result);
        Assert.Equal(2, rig.Provider.Requests.Count);
    }

    // ---- how it ends otherwise
    [Fact]
    public async Task A_failed_review_is_a_result_that_says_so()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.Fail(new ProviderException(ProviderErrorKind.BadRequest, "the server refused the request"));

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(ReviewVerdict.NoAnswer, result.Verdict);
        Assert.Equal("the server refused the request", result.Reason);
    }

    [Fact]
    public async Task A_cancelled_review_is_a_result_that_says_so()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.Hang();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var review = rig.Session.RunReviewAsync("review_test", "the feature works", cancel.Token);
        await Wait.UntilAsync(() => rig.Provider.Requests.Count == 2, Token);
        await cancel.CancelAsync();
        var result = await review;

        Assert.Equal(ReviewVerdict.NoAnswer, result.Verdict);
        Assert.Equal("the review was cancelled", result.Reason);
    }

    [Fact]
    public async Task A_review_that_reaches_the_run_limit_is_a_result_that_says_so()
    {
        using var rig = new Rig(worker: Worker.Replace("\"systemPrompt\": \"you work\",", "\"systemPrompt\": \"you work\", \"limits\": { \"maxSteps\": 1 },"));
        await rig.Built();
        rig.Provider.ToolCall("review_read", "{}");

        var result = await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(ReviewVerdict.NoAnswer, result.Verdict);
        Assert.Equal("the review stopped at the run limit maxSteps", result.Reason);
    }

    // ---- what the reviewer is
    [Fact]
    public async Task The_reviewer_has_its_own_prompt_and_the_two_review_tools_and_neither_write_nor_edit()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Answer("complete", "ok");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        var build = rig.Provider.Requests[0];
        var review = rig.Provider.Requests[1];
        Assert.Contains("you work", build.SystemPrompt);
        Assert.Contains(build.Tools, t => t.Name is "write");
        Assert.DoesNotContain(build.Tools, t => t.Name is "review_read" or "review_answer");

        Assert.StartsWith("You are a reviewer.", review.SystemPrompt);
        Assert.DoesNotContain("you work", review.SystemPrompt);
        Assert.Contains($"Started by: session {rig.Session.Id} (agent worker) started this run as a reviewer.", review.SystemPrompt);
        Assert.Contains("Working folder:", review.SystemPrompt);
        Assert.Contains(review.Tools, t => t.Name == "review_read");
        Assert.Contains(review.Tools, t => t.Name == "review_answer");
        Assert.Contains(review.Tools, t => t.Name == "read");
        Assert.Contains(review.Tools, t => t.Name == "bash");
        Assert.DoesNotContain(review.Tools, t => t.Name is "write" or "edit" or "subagent" or "question");
    }

    [Fact]
    public async Task The_reviewer_is_offered_the_review_tools_even_when_its_agent_lists_none_of_them()
    {
        using var rig = new Rig(worker: """{ "name": "worker", "systemPrompt": "you work", "tools": { "read": "allow" } }""");
        await rig.Built();
        rig.Answer("complete", "ok");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(["read", "review_answer", "review_read"], rig.Provider.Requests[1].Tools.Select(t => t.Name).Order());
    }

    [Fact]
    public async Task The_reviewer_runs_on_the_sessions_current_model_and_effort_with_the_text_as_its_task()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Session.SetReasoningEffort("high");
        rig.Answer("complete", "ok");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        var review = rig.Provider.Requests[1];
        Assert.Equal(("llama/local", "high"), (review.Model.Name, review.ReasoningEffort));
        Assert.Equal("Review whether this holds for the work in the session under review:\n\nthe feature works", Assert.Single(review.Messages).Text);
    }

    // ---- where it is stored
    [Fact]
    public async Task The_reviewers_messages_are_stored_with_the_review_id_and_stay_out_of_the_sessions_own_context()
    {
        using var rig = new Rig();
        await rig.Built();
        var before = rig.Session.Messages.Count;
        rig.Answer("complete", "ok");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(before, rig.Session.Messages.Count);
        Assert.Equal(["build X", "built it"], rig.Own.Select(m => m.Text));
        var tagged = rig.ReviewerMessages();
        Assert.Equal([Role.User, Role.Assistant], tagged.Select(m => m.Role));
        Assert.All(tagged, m => Assert.StartsWith("review_", m.SubagentId));
        Assert.Single(tagged.Select(m => m.SubagentId).Distinct());
        Assert.DoesNotContain(rig.Session.Context(), m => m.SubagentId is not null);
    }

    // ---- review_read
    [Fact]
    public async Task Review_read_shows_the_sessions_own_messages_and_none_of_the_reviewers()
    {
        using var rig = new Rig();
        await rig.Built();
        rig.Provider.ToolCall("review_read", "{}", "r1");
        rig.Answer("complete", "ok");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        string output = rig.ReviewerMessages().SelectMany(m => m.ToolCalls).Single(c => c.Tool == "review_read").Output;
        Assert.Equal("you:\nbuild X\n\nassistant:\nbuilt it\n", output.Replace("\r", string.Empty) + (output.EndsWith('\n') ? string.Empty : "\n"));
    }

    [Fact]
    public async Task Review_read_keeps_the_newest_messages_with_last_and_the_matching_ones_with_search_ignoring_case()
    {
        using var rig = new Rig();
        rig.Provider.Text("first answer about APPLES");
        await rig.Session.RunAsync("one", Token);
        rig.Provider.Text("second answer about pears");
        await rig.Session.RunAsync("two", Token);
        rig.Provider.ToolCall("review_read", """{"last":1}""", "r1");
        rig.Provider.ToolCall("review_read", """{"search":"apples"}""", "r2");
        rig.Provider.ToolCall("review_read", """{"search":"apples","last":1}""", "r3");
        rig.Provider.ToolCall("review_read", """{"search":"bananas"}""", "r4");
        rig.Answer("complete", "ok", callId: "a1");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        var outputs = rig.ReviewerMessages().SelectMany(m => m.ToolCalls).Where(c => c.Tool == "review_read").ToDictionary(c => c.CallId, c => c.Output.Replace("\r", string.Empty));
        Assert.Equal("assistant:\nsecond answer about pears", outputs["r1"].Trim());
        Assert.Equal("assistant:\nfirst answer about APPLES", outputs["r2"].Trim());
        Assert.Equal("assistant:\nfirst answer about APPLES", outputs["r3"].Trim());
        Assert.Equal("No messages match.", outputs["r4"]);
    }

    [Fact]
    public async Task Review_read_searches_tool_arguments_and_output_and_refuses_a_last_below_one()
    {
        using var rig = new Rig();
        File.WriteAllText(Path.Combine(rig.H.Folder, "notes.txt"), "the secret word is plugh");
        rig.Provider.ToolCall("read", JsonSerializer.Serialize(new { filePath = Path.Combine(rig.H.Folder, "notes.txt") }), "c1");
        rig.Provider.Text("read it");
        await rig.Session.RunAsync("look at the notes", Token);
        rig.Provider.ToolCall("review_read", """{"search":"plugh"}""", "r1");
        rig.Provider.ToolCall("review_read", """{"last":0}""", "r2");
        rig.Answer("complete", "ok", callId: "a1");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        var outputs = rig.ReviewerMessages().SelectMany(m => m.ToolCalls).Where(c => c.Tool == "review_read").ToDictionary(c => c.CallId);
        Assert.Contains("· read", outputs["r1"].Output);
        Assert.Equal(ToolStatus.Error, outputs["r2"].Status);
        Assert.Contains("at least 1", outputs["r2"].Output);
    }

    [Fact]
    public async Task A_permission_the_reviewers_rules_would_ask_about_is_declined_and_never_reaches_the_user()
    {
        var user = new CountingPrompt();
        using var rig = new Rig(prompt: user);
        rig.Provider.ToolCall("bash", """{"command":"echo hi","description":"greet"}""", "own-bash");
        rig.Provider.Text("ran it");
        await rig.Session.RunAsync("greet", Token);
        Assert.Equal(1, user.Asked);
        rig.Provider.ToolCall("bash", """{"command":"echo hi","description":"greet"}""", "review-bash");
        rig.Answer("complete", "ok", callId: "a1");

        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);

        Assert.Equal(1, user.Asked);
        var attempt = rig.ReviewerMessages().SelectMany(m => m.ToolCalls).Single(c => c.CallId == "review-bash");
        Assert.Equal(ToolStatus.Denied, attempt.Status);
    }

    private sealed class CountingPrompt : IPermissionPrompt
    {
        public int Asked { get; private set; }

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(PermissionAnswer.AllowOnce);
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly IPermissionPrompt _prompt;

        public Rig(string worker = Worker, IPermissionPrompt? prompt = null)
        {
            _prompt = prompt ?? new DenyingPermissionPrompt();
            H = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "worker.json"), worker));
            Session = AgentSession.Create(Services(), H.Sink, H.Folder, "worker", null);
        }

        public SessionHarness H { get; }
        public AgentSession Session { get; }
        public ScriptedProvider Provider => H.Provider;

        /// <summary>The session's own stored messages.</summary>
        public IReadOnlyList<Message> Own => H.Store.Messages(Session.Id);

        /// <summary>The session does its work: one prompt, one reply (the first scripted call).</summary>
        public async Task Built()
        {
            Provider.Text("built it");
            await Session.RunAsync("build X", Token);
        }

        /// <summary>The reviewer's next step calls <c>review_answer</c>.</summary>
        public void Answer(string verdict, string reason, string callId = "answer-1") =>
            Provider.ToolCall("review_answer", JsonSerializer.Serialize(new { verdict, reason }), callId);

        /// <summary>The messages of every review on the session's row.</summary>
        public IReadOnlyList<Message> ReviewerMessages() => [.. H.Store.Messages(Session.Id, subagents: true).Where(m => m.SubagentId is not null)];

        public void Dispose()
        {
            Session.Dispose();
            H.Dispose();
        }

        /// <summary>Services whose tools are wired as <c>kc</c> wires them, on the scripted provider.</summary>
        private SessionServices Services()
        {
            var wired = KitsuneCode.Cli.SessionWiring.Services(ConfigLoader.Load(H.Paths), H.Store, new HttpClient(), _prompt, new FixedElicitationAnswer("decline"), questions: null);
            return new SessionServices
            {
                Config = wired.Config, Store = wired.Store, Providers = H.Provider, Tools = wired.Tools,
                Elicitation = wired.Elicitation, GenerateTitles = false, Delay = (_, _) => Task.CompletedTask,
            };
        }
    }
}
