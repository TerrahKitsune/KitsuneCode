using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>review</c> tool: an agent has the reviewer of <c>/review</c> check its own work and gets the verdict as the tool result.</summary>
public class ReviewToolTests
{
    private const string Worker = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "write": "allow", "question": "allow", "subagent": "allow", "review": "allow" }
        }
        """;

    private const string WithoutReview = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "question": "allow", "subagent": "allow" }
        }
        """;

    private const string RequestText = "the user request";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the result
    [Theory]
    [InlineData("complete")]
    [InlineData("incomplete")]
    [InlineData("impossible")]
    public async Task A_verdict_is_the_tool_result_and_not_an_error(string verdict)
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Answer(verdict, "looked at it");
        rig.Provider.Text("carrying on");

        var result = await rig.Session.RunAsync("build X", Token);

        Assert.Equal("stop", result.Finish);
        var call = rig.ReviewCall();
        Assert.Equal($"{verdict}: looked at it", call.Output);
        Assert.Equal(ToolStatus.Ok, call.Status);
    }

    [Fact]
    public async Task A_review_without_a_verdict_is_an_error_result_with_the_reason_and_the_reviewers_last_text()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Provider.Text("I could not tell");
        rig.Provider.Text("still could not tell");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        var call = rig.ReviewCall();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Contains("ended without a verdict", call.Output);
        Assert.Contains("stopped without calling review_answer", call.Output);
        Assert.Contains("still could not tell", call.Output);
    }

    [Fact]
    public async Task An_empty_text_is_an_argument_error()
    {
        using var rig = new Rig();
        rig.Review("  ");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        var call = rig.ReviewCall();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Contains("text", call.Output);
        Assert.Equal(2, rig.Provider.Requests.Count);
    }

    // ---- what it does not do
    [Fact]
    public async Task A_tool_call_adds_no_review_message_and_no_review_started_event_and_the_progress_carries_the_call_id()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Answer("complete", "ok");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        Assert.DoesNotContain(rig.Session.Messages, m => m.Source == ReviewMessage.Source);
        Assert.Empty(rig.H.Sink.Of<ReviewStarted>());
        var progress = rig.H.Sink.Of<SubAgentProgress>().ToList();
        Assert.NotEmpty(progress);
        Assert.All(progress, p => Assert.Equal("call-R", p.SubagentId));
        Assert.True(progress[^1].Done);
    }

    [Fact]
    public async Task The_reviewers_messages_are_stored_with_the_call_id_and_stay_out_of_the_agents_context()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Answer("complete", "ok");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        var tagged = rig.H.Store.Messages(rig.Session.Id, subagents: true).Where(m => m.SubagentId is not null).ToList();
        Assert.NotEmpty(tagged);
        Assert.All(tagged, m => Assert.Equal("call-R", m.SubagentId));
        Assert.DoesNotContain(rig.Session.Context(), m => m.SubagentId is not null);
        Assert.Equal($"Review whether this holds for the work in the session under review:\n\n{RequestText}", tagged[0].Text);
    }

    [Fact]
    public async Task The_reviewers_steps_count_in_the_runs_totals_and_limits()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Answer("complete", "ok");
        rig.Provider.Text("carrying on");

        var result = await rig.Session.RunAsync("build X", Token);

        Assert.Equal(3, result.Totals.Steps); // the agent's call, the reviewer's answer, the agent's last step
        Assert.Equal(2, result.Totals.ToolCalls);
    }

    [Fact]
    public async Task A_run_limit_reached_inside_the_review_is_an_error_result_not_a_crash()
    {
        using var rig = new Rig(Worker.Replace("\"systemPrompt\": \"you work\",", "\"systemPrompt\": \"you work\", \"limits\": { \"maxSteps\": 1 },"));
        rig.Review(RequestText);
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        var call = rig.ReviewCall();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Contains("run limit", call.Output);
    }

    // ---- review_read in the middle of the agent's turn
    [Fact]
    public async Task Review_read_shows_the_agents_own_review_call_as_running()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Provider.ToolCall("review_read", "{}", "r1");
        rig.Answer("complete", "ok");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        var read = rig.H.Store.Messages(rig.Session.Id, subagents: true).SelectMany(m => m.ToolCalls).Single(c => c.Tool == "review_read");
        Assert.Equal(ToolStatus.Ok, read.Status);
        Assert.Contains("· review", read.Output);
        Assert.Contains("→ running", read.Output);
    }

    // ---- how it is shown
    [Fact]
    public void The_window_draws_the_call_as_a_block_that_counts_the_reviewers_steps_and_then_shows_the_result()
    {
        var blocks = new List<KitsuneCode.Cli.Ui.Block>();
        var builder = new KitsuneCode.Cli.Ui.TranscriptBuilder(blocks);
        var input = JsonDocument.Parse("""{"text":"the login page works","description":"login page"}""").RootElement;

        builder.Apply(new ToolStarted("call-R", "review", input));
        var block = blocks.Single();
        Assert.Equal(("review  login page", "running…"), (block.Title, block.Status));

        builder.Apply(new SubAgentProgress("call-R", 2, 3, false));
        Assert.Equal("running… 2 steps", block.Status);

        builder.Apply(new ToolFinished("call-R", "review", "ok", "incomplete: one test fails", false, 1200));
        Assert.Contains("✓", block.Status);
        Assert.Contains("incomplete: one test fails", block.Body.ToString());
    }

    [Fact]
    public async Task Kc_read_prints_the_reviewers_messages_under_the_review_call()
    {
        using var rig = new Rig();
        rig.Review(RequestText);
        rig.Answer("complete", "ok");
        rig.Provider.Text("carrying on");

        await rig.Session.RunAsync("build X", Token);

        string text = KitsuneCode.Core.Control.TranscriptText.Render(rig.H.Store.Messages(rig.Session.Id, subagents: true));
        Assert.Contains("sub-agent call-R:", text);
        Assert.Contains("review_answer", text);
    }

    // ---- who is offered it
    [Fact]
    public async Task An_agent_that_lists_review_is_offered_it_and_one_that_does_not_is_not()
    {
        using (var listed = new Rig())
        {
            listed.Provider.Text("done");
            await listed.Session.RunAsync("build X", Token);
            Assert.Contains(listed.Provider.Requests[0].Tools, t => t.Name == "review");
        }

        using var unlisted = new Rig(WithoutReview);
        unlisted.Provider.Text("done");
        await unlisted.Session.RunAsync("build X", Token);
        Assert.DoesNotContain(unlisted.Provider.Requests[0].Tools, t => t.Name == "review");
    }

    [Fact]
    public async Task Neither_a_sub_agent_nor_a_reviewer_is_offered_it()
    {
        using var rig = new Rig();
        rig.Provider.ToolCall("subagent", JsonSerializer.Serialize(new { tasks = new[] { "look" } }), "call-S");
        rig.Provider.Text("looked");
        rig.Review(RequestText);
        rig.Answer("complete", "ok");
        rig.Provider.Text("done");

        await rig.Session.RunAsync("build X", Token);

        var requests = rig.Provider.Requests;
        Assert.Equal(5, requests.Count);
        Assert.Contains(requests[0].Tools, t => t.Name == "review");
        Assert.DoesNotContain(requests[1].Tools, t => t.Name == "review"); // the sub-agent
        Assert.DoesNotContain(requests[3].Tools, t => t.Name == "review"); // the reviewer
        Assert.Contains(requests[3].Tools, t => t.Name == "review_answer");
    }

    [Fact]
    public async Task A_child_session_is_not_offered_it()
    {
        using var rig = new Rig();
        using var child = AgentSession.Create(rig.Services(), rig.H.Sink, rig.H.Folder, "worker", null, rig.Session.Id);
        rig.Provider.Text("done");

        await child.RunAsync("build X", Token);

        Assert.DoesNotContain(rig.Provider.Requests[0].Tools, t => t.Name == "review");
    }

    private sealed class Rig : IDisposable
    {
        public Rig(string worker = Worker)
        {
            H = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "worker.json"), worker));
            Session = AgentSession.Create(Services(), H.Sink, H.Folder, "worker", null);
        }

        public SessionHarness H { get; }
        public AgentSession Session { get; }
        public ScriptedProvider Provider => H.Provider;

        /// <summary>The agent's next step calls <c>review</c>.</summary>
        public void Review(string text) =>
            Provider.ToolCall("review", JsonSerializer.Serialize(new { text, description = "the request" }), "call-R");

        /// <summary>The reviewer's next step calls <c>review_answer</c>.</summary>
        public void Answer(string verdict, string reason) =>
            Provider.ToolCall("review_answer", JsonSerializer.Serialize(new { verdict, reason }), "answer-1");

        public ToolCallPart ReviewCall() => Session.Messages.SelectMany(m => m.ToolCalls).Single(c => c.Tool == "review");

        public void Dispose()
        {
            Session.Dispose();
            H.Dispose();
        }

        /// <summary>Services whose tools are wired as <c>kc</c> wires them, on the scripted provider.</summary>
        public SessionServices Services()
        {
            var wired = KitsuneCode.Cli.SessionWiring.Services(ConfigLoader.Load(H.Paths), H.Store, new HttpClient(), new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"), questions: null);
            return new SessionServices
            {
                Config = wired.Config, Store = wired.Store, Providers = H.Provider, Tools = wired.Tools,
                Elicitation = wired.Elicitation, GenerateTitles = false, Delay = (_, _) => Task.CompletedTask,
            };
        }
    }
}
