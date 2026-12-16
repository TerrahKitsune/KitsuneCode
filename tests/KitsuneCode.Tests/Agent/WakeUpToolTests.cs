using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>The <c>wakeup</c> tool: the model schedules a turn of its own, where scheduled turns fire and for an agent that lists it.</summary>
public class WakeUpToolTests
{
    private const string Worker = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "subagent": "allow", "wakeup": "allow" }
        }
        """;

    private const string WithoutWakeUp = """
        {
          "name": "worker", "systemPrompt": "you work",
          "tools": { "read": "allow", "subagent": "allow" }
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the call
    [Fact]
    public async Task A_call_schedules_the_wake_up_and_the_result_says_when_it_fires_and_that_a_newer_call_replaces_it()
    {
        using var rig = new Rig();
        rig.WakeUp(60, "check the build", "the build to finish");
        rig.Provider.Text("waiting");

        await rig.Session.RunAsync("build X", Token);

        var call = rig.WakeUpCalls().Single();
        Assert.Equal(ToolStatus.Ok, call.Status);
        Assert.Equal("Scheduled: you wake up 60 s after this turn ends, waiting for the build to finish. A newer wakeup call replaces this one.", call.Output);
        var entry = Assert.Single(rig.Session.Schedule);
        Assert.Equal((ScheduleEntry.WakeUp, "check the build", "the build to finish"), (entry.Kind, entry.Prompt, entry.Description));
        Assert.Equal(rig.H.Time.GetUtcNow() + TimeSpan.FromSeconds(60), entry.Due);
    }

    [Fact]
    public async Task A_second_call_replaces_the_first_and_says_so()
    {
        using var rig = new Rig();
        rig.WakeUp(60, "check the build", "the build to finish", "call-1");
        rig.WakeUp(120, "check the deploy", "the deploy", "call-2");
        rig.Provider.Text("waiting");

        await rig.Session.RunAsync("build X", Token);

        Assert.EndsWith("It replaced the wake-up that waited for the build to finish.", rig.WakeUpCalls()[1].Output);
        Assert.Equal("the deploy", Assert.Single(rig.Session.Schedule).Description);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(86401)]
    public async Task A_delay_outside_10_seconds_to_24_hours_is_an_error_result_with_the_range(int delay)
    {
        using var rig = new Rig();
        rig.WakeUp(delay, "check", "the build");
        rig.Provider.Text("ok");

        await rig.Session.RunAsync("build X", Token);

        var call = rig.WakeUpCalls().Single();
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Contains("from 10 to 86400 seconds", call.Output);
        Assert.Empty(rig.Session.Schedule);
    }

    [Fact]
    public async Task An_empty_description_is_an_argument_error()
    {
        using var rig = new Rig();
        rig.WakeUp(60, "check", " ");
        rig.Provider.Text("ok");

        await rig.Session.RunAsync("build X", Token);

        Assert.Equal(ToolStatus.Error, rig.WakeUpCalls().Single().Status);
        Assert.Empty(rig.Session.Schedule);
    }

    // ---- who is offered it
    [Fact]
    public async Task An_agent_that_lists_wakeup_is_offered_it_where_turns_fire_and_one_that_does_not_is_not()
    {
        using (var listed = new Rig())
        {
            listed.Provider.Text("done");
            await listed.Session.RunAsync("build X", Token);
            Assert.Contains(listed.Provider.Requests[0].Tools, t => t.Name == WakeUpTool.ToolName);
        }

        using var unlisted = new Rig(WithoutWakeUp);
        unlisted.Provider.Text("done");
        await unlisted.Session.RunAsync("build X", Token);
        Assert.DoesNotContain(unlisted.Provider.Requests[0].Tools, t => t.Name == WakeUpTool.ToolName);
    }

    [Fact]
    public async Task A_plain_kc_run_is_not_offered_it()
    {
        using var rig = new Rig(runsScheduledTurns: false);
        rig.Provider.Text("done");

        await rig.Session.RunAsync("build X", Token);

        Assert.DoesNotContain(rig.Provider.Requests[0].Tools, t => t.Name == WakeUpTool.ToolName);
    }

    [Fact]
    public async Task A_sub_agent_is_not_offered_it()
    {
        using var rig = new Rig();
        rig.Provider.ToolCall("subagent", JsonSerializer.Serialize(new { tasks = new[] { "look" } }), "call-S");
        rig.Provider.Text("looked");
        rig.Provider.Text("done");

        await rig.Session.RunAsync("build X", Token);

        var requests = rig.Provider.Requests;
        Assert.Contains(requests[0].Tools, t => t.Name == WakeUpTool.ToolName);
        Assert.DoesNotContain(requests[1].Tools, t => t.Name == WakeUpTool.ToolName);
    }

    [Fact]
    public async Task A_child_session_is_not_offered_it()
    {
        using var rig = new Rig();
        using var child = AgentSession.Create(rig.Services(), rig.H.Sink, rig.H.Folder, "worker", null, rig.Session.Id);
        rig.Provider.Text("done");

        await child.RunAsync("build X", Token);

        Assert.DoesNotContain(rig.Provider.Requests[0].Tools, t => t.Name == WakeUpTool.ToolName);
    }

    [Fact]
    public void Wakeup_is_a_tool_name_a_command_cannot_take()
    {
        Assert.True(BuiltInTools.IsToolName(WakeUpTool.ToolName));
    }

    private sealed class Rig : IDisposable
    {
        private readonly bool _runsScheduledTurns;

        public Rig(string worker = Worker, bool runsScheduledTurns = true)
        {
            _runsScheduledTurns = runsScheduledTurns;
            H = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "worker.json"), worker));
            Session = AgentSession.Create(Services(), H.Sink, H.Folder, "worker", null);
        }

        public SessionHarness H { get; }
        public AgentSession Session { get; }
        public ScriptedProvider Provider => H.Provider;

        /// <summary>The agent's next step calls <c>wakeup</c>.</summary>
        public void WakeUp(int delay, string prompt, string description, string callId = "call-W") =>
            Provider.ToolCall(WakeUpTool.ToolName, JsonSerializer.Serialize(new { delay, prompt, description }), callId);

        public List<ToolCallPart> WakeUpCalls() => [.. Session.Messages.SelectMany(m => m.ToolCalls).Where(c => c.Tool == WakeUpTool.ToolName)];

        public void Dispose()
        {
            Session.Dispose();
            H.Dispose();
        }

        /// <summary>Services whose tools are wired as <c>kc</c> wires them, on the scripted provider.</summary>
        public SessionServices Services()
        {
            var wired = KitsuneCode.Cli.SessionWiring.Services(ConfigLoader.Load(H.Paths), H.Store, new HttpClient(), new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"), questions: null, runsScheduledTurns: _runsScheduledTurns);
            return new SessionServices
            {
                Config = wired.Config, Store = wired.Store, Providers = H.Provider, Tools = wired.Tools, Elicitation = wired.Elicitation,
                GenerateTitles = false, Delay = (_, _) => Task.CompletedTask, Time = H.Time, RunsScheduledTurns = wired.RunsScheduledTurns,
            };
        }
    }
}
