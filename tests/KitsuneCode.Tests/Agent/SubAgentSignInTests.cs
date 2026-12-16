using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Tests.Mcp;

namespace KitsuneCode.Tests.Agent;

/// <summary>
/// A sub-agent never signs in: its call to a server that needs a sign-in is told it can only be done in the window, and no browser
/// opens, even in a window session. The same call from the session itself signs in.
/// </summary>
public class SubAgentSignInTests
{
    private const string Ping = "mcp__secure__ping";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sub_agent_call_is_told_to_sign_in_in_the_window_and_no_browser_opens()
    {
        await using var fake = new FakeOAuthServer();
        using var rig = new Rig(fake);
        rig.Provider.ToolCall("probe", "{}", "probe-1");
        rig.Provider.ToolCall("review_answer", """{"verdict":"complete","reason":"ok"}""", "answer-1");

        await rig.Session.ReviewRunAsync("the feature works", Token);

        Assert.Equal([$"{Ping} could not run: secure needs the user to sign in, which can only be done in the window (/mcp)."], rig.Outputs);
        Assert.Equal(0, fake.Browser.Opened);

        var fromTheSession = await rig.Session.Mcp.Tools.Single(t => t.Name == Ping).ExecuteAsync(default, rig.Context(), Token);

        Assert.EndsWith("pong", fromTheSession.Output, StringComparison.Ordinal);
        Assert.Equal(1, fake.Browser.Opened);
    }

    /// <summary>A window session (it has a sign-in seam) whose reviewer has a <c>probe</c> tool that calls the server's tool.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly SessionHarness _harness;

        public Rig(FakeOAuthServer fake)
        {
            _harness = new SessionHarness(paths => Configure(paths, fake))
            {
                McpSignIn = fake.Browser,
                ToolBoxFactory = (_, session) => new ToolBox(session.IsReview
                    ? [new ReviewAnswerTool(session), new ProbeTool(this, session)]
                    : [new ReviewTool(session)]),
            };
            Session = _harness.NewSession();
        }

        public AgentSession Session { get; }

        public ScriptedProvider Provider => _harness.Provider;

        /// <summary>What the server's tool answered each probe.</summary>
        public List<string> Outputs { get; } = [];

        public ToolContext Context() => new() { SessionId = "s", WorkingFolder = _harness.Folder, SessionLogDir = _harness.Folder, CallId = "c" };

        public void Dispose()
        {
            Session.Dispose();
            _harness.Dispose();
        }

        /// <summary>The server, and the tools it reported before, so they are offered and a call can start it.</summary>
        private static void Configure(KitsunePaths paths, FakeOAuthServer fake)
        {
            File.WriteAllText(paths.McpFile, $$"""{ "servers": { "secure": { "type": "http", "url": "{{fake.McpUrl}}", "timeoutMs": 10000 } } }""");
            var schema = JsonDocument.Parse("""{"type":"object"}""").RootElement;
            new McpToolCache(paths.McpCacheDir, new FileLog(Path.Combine(paths.Root, "cache.log"))).Write("secure", [new McpReportedTool("ping", "Pings.", schema)]);
        }

        private sealed class ProbeTool(Rig rig, AgentSession reviewer) : ITool
        {
            public string Name => "probe";
            public string Description => "Calls the secure server's tool.";
            public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

            public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
            {
                var result = await reviewer.Mcp.Tools.Single(t => t.Name == Ping).ExecuteAsync(default, context, cancellationToken);
                rig.Outputs.Add(result.Output);
                return result;
            }
        }
    }
}
