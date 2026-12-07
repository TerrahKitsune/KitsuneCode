using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Tests.Agent;

/// <summary>Nobody is asked during a review: an MCP server's elicitation is declined, as it is for a sub-agent, however the review started.</summary>
public class ReviewElicitationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_elicitation_during_a_review_command_run_is_declined_and_never_reaches_the_user()
    {
        using var rig = new Rig();
        rig.Provider.ToolCall("probe", "{}", "probe-1");
        rig.Provider.ToolCall("review_answer", """{"verdict":"complete","reason":"ok"}""", "answer-1");

        await rig.Session.ReviewRunAsync("the feature works", Token);

        Assert.Equal(["decline"], rig.Actions);
        Assert.Equal([1], rig.RunningDuringProbe);
        Assert.Equal(0, rig.User.Asked);
        Assert.Equal(0, rig.Session.SubAgentsRunning);
    }

    [Fact]
    public async Task An_elicitation_during_a_review_tool_call_is_declined_and_never_reaches_the_user()
    {
        using var rig = new Rig();
        rig.Provider.ToolCall("review", """{"text":"the feature works"}""", "call-R");
        rig.Provider.ToolCall("probe", "{}", "probe-1");
        rig.Provider.ToolCall("review_answer", """{"verdict":"complete","reason":"ok"}""", "answer-1");
        rig.Provider.Text("done");

        await rig.Session.RunAsync("build X", Token);

        Assert.Equal(["decline"], rig.Actions);
        Assert.Equal([1], rig.RunningDuringProbe);
        Assert.Equal(0, rig.User.Asked);
        Assert.Equal(0, rig.Session.SubAgentsRunning);
    }

    [Fact]
    public async Task An_elicitation_outside_a_review_still_reaches_the_user()
    {
        using var rig = new Rig();

        var result = await rig.Session.Elicitation.ElicitAsync("server", rig.Form(), Token);

        Assert.Equal("accept", result.Action);
        Assert.Equal(1, rig.User.Asked);
    }

    [Fact]
    public async Task A_review_that_is_cancelled_or_fails_stops_counting_as_running()
    {
        using var rig = new Rig();
        rig.Provider.Hang();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = rig.Session.RunReviewAsync("review_test", "the feature works", cancel.Token);
        await Wait.UntilAsync(() => rig.Provider.Requests.Count == 1, Token);
        Assert.Equal(1, rig.Session.SubAgentsRunning);
        await cancel.CancelAsync();
        await cancelled;
        Assert.Equal(0, rig.Session.SubAgentsRunning);

        rig.Provider.Fail(new ProviderException(ProviderErrorKind.BadRequest, "the server refused the request"));
        await rig.Session.RunReviewAsync("review_test", "the feature works", Token);
        Assert.Equal(0, rig.Session.SubAgentsRunning);
    }

    /// <summary>A session whose reviewer has a <c>probe</c> tool that asks the session's MCP elicitation handler.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly SessionHarness _harness;

        public Rig()
        {
            _harness = new SessionHarness
            {
                ToolBoxFactory = (_, session) => new ToolBox(session.IsReview
                    ? [new ReviewAnswerTool(session), new ProbeTool(this, session)]
                    : [new ReviewTool(session)]),
            };
            var services = _harness.Services();
            Session = AgentSession.Create(
                new SessionServices
                {
                    Config = services.Config,
                    Store = services.Store,
                    Providers = services.Providers,
                    Tools = services.Tools,
                    Delay = services.Delay,
                    Elicitation = User,
                },
                _harness.Sink,
                _harness.Folder,
                null,
                null);
        }

        public AgentSession Session { get; }
        public ScriptedProvider Provider => _harness.Provider;
        public AskingUser User { get; } = new();

        /// <summary>What the elicitation handler answered each probe.</summary>
        public List<string?> Actions { get; } = [];

        /// <summary>The count of running sub-agents and reviews when each probe asked.</summary>
        public List<int> RunningDuringProbe { get; } = [];

        public ElicitRequestParams Form() => new() { Message = "Pick a colour", RequestedSchema = new ElicitRequestParams.RequestSchema() };

        public void Dispose()
        {
            Session.Dispose();
            _harness.Dispose();
        }

        private sealed class ProbeTool(Rig rig, AgentSession reviewer) : ITool
        {
            public string Name => "probe";
            public string Description => "Asks the way an MCP server's elicitation does.";
            public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

            public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
            {
                rig.RunningDuringProbe.Add(rig.Session.SubAgentsRunning);
                var result = await reviewer.Elicitation.ElicitAsync("server", rig.Form(), cancellationToken);
                rig.Actions.Add(result.Action);
                return new ToolResult(result.Action ?? string.Empty);
            }
        }
    }

    /// <summary>The user's side of an elicitation: accepts, and counts how often it was asked.</summary>
    private sealed class AskingUser : IElicitationHandler
    {
        public int Asked { get; private set; }

        public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            Asked++;
            return ValueTask.FromResult(new ElicitResult { Action = "accept" });
        }
    }
}
