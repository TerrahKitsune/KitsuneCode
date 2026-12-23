using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.Sessions;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

/// <summary>The repeat guard: the model is told at the limit, then asked about (attended) or stopped (unattended) when it repeats the call anyway.</summary>
public class RepeatGuardTests
{
    private static JsonElement Same => JsonSerializer.SerializeToElement(new { pattern = "*" });

    private static JsonElement Other => JsonSerializer.SerializeToElement(new { pattern = "*.x" });

    [Fact]
    public async Task At_the_limit_the_call_is_refused_with_a_way_out_for_waiting_and_nobody_is_asked()
    {
        var prompt = new ScriptedPrompt();
        var (box, context, dir) = Box(prompt);
        using (dir)
        {
            var results = await CallAsync(box, context, 4);

            Assert.Equal([false, false, false, true], results.Select(r => r.Denied));
            Assert.Contains("identical to the previous 3 in a row", results[3].Output);
            Assert.Contains("wait longer in a single call", results[3].Output);
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task The_next_identical_call_asks_with_the_count_and_a_different_call_in_between_starts_both_stages_over()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box(prompt);
        using (dir)
        {
            await CallAsync(box, context, 4);
            await CallAsync(box, context, 1);
            var asked = Assert.Single(prompt.Asked);
            Assert.Equal((5, "glob"), (asked.RepeatedCalls, asked.Tool));

            Assert.False((await CallAsync(box, context, 1, Other))[0].Denied);
            var again = await CallAsync(box, context, 4);
            Assert.Equal([false, false, false, true], again.Select(r => r.Denied));
            Assert.Single(prompt.Asked);
        }
    }

    [Fact]
    public async Task Allow_runs_the_call_and_the_guard_starts_over()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AllowOnce);
        var (box, context, dir) = Box(prompt);
        using (dir)
        {
            await CallAsync(box, context, 4);
            var allowed = await CallAsync(box, context, 1);
            Assert.False(allowed[0].Denied);

            var next = await CallAsync(box, context, 4);
            Assert.Equal([false, false, false, true], next.Select(r => r.Denied));
            Assert.Contains("identical to the previous 3 in a row", next[3].Output);
        }
    }

    [Fact]
    public async Task Refuse_tells_the_model_and_a_further_identical_call_asks_again()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny, PermissionAnswer.Deny);
        var (box, context, dir) = Box(prompt);
        using (dir)
        {
            await CallAsync(box, context, 4);
            var refused = (await CallAsync(box, context, 1))[0];
            Assert.True(refused.Denied);
            Assert.Equal("The user refused this call: the same glob call has been made 5 times in a row. Do not repeat it; try a different approach or explain what is blocking you.", refused.Output);

            Assert.True((await CallAsync(box, context, 1))[0].Denied);
            Assert.Equal([5, 6], prompt.Asked.Select(a => a.RepeatedCalls));
        }
    }

    [Fact]
    public async Task With_nobody_to_ask_the_call_after_the_refusal_ends_the_run_as_a_limit()
    {
        var (box, context, dir) = Box(new DenyingPermissionPrompt());
        using (dir)
        {
            await CallAsync(box, context, 4);

            var limit = await Assert.ThrowsAsync<LimitReachedException>(() => CallAsync(box, context, 1));
            Assert.Equal("repeatLimit", limit.Limit);
        }
    }

    [Fact]
    public async Task A_repeat_limit_of_zero_never_refuses_or_asks()
    {
        var prompt = new ScriptedPrompt();
        var (box, context, dir) = Box(prompt, repeatLimit: 0);
        using (dir)
        {
            var results = await CallAsync(box, context, 10);

            Assert.DoesNotContain(results, r => r.Denied);
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task An_unattended_run_whose_model_repeats_a_call_past_the_refusal_ends_with_finish_limit()
    {
        using var h = Unattended();
        h.ToolBoxFactory = (profile, _) => new GatedToolBox(profile.Config, BuiltInTools.Create(profile.Config, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()), new SessionPermissions(), new DenyingPermissionPrompt());
        for (int i = 0; i < 5; i++)
        {
            h.Provider.ToolCall("glob", """{"pattern":"*"}""", $"call-{i}");
        }

        using var session = h.NewSession("rep");

        var result = await session.RunAsync("go", TestContext.Current.CancellationToken);

        Assert.Equal(("limit", ExitCode.Limit), (result.Finish, result.ExitCode));
        Assert.Equal("repeatLimit", Assert.Single(h.Sink.Of<LimitHit>()).Limit);
        var calls = h.Store.Messages(session.Id).SelectMany(m => m.ToolCalls).ToList();
        Assert.DoesNotContain(calls, c => c.Status == KitsuneCode.Core.Conversation.ToolStatus.Running);
        Assert.Equal(5, calls.Count);
    }

    [Fact]
    public async Task A_scheduled_turn_starts_the_guard_over_and_still_catches_a_loop_within_the_turn()
    {
        using var h = Unattended();
        h.RunsScheduledTurns = true;
        h.ToolBoxFactory = (profile, session) => new GatedToolBox(profile.Config, BuiltInTools.Create(profile.Config, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()), session.Permissions, new DenyingPermissionPrompt());
        using var session = h.NewSession("rep");
        session.SetLoop(TimeSpan.FromMinutes(1), "check in");

        for (int turn = 0; turn < 5; turn++)
        {
            h.Provider.ToolCall("glob", """{"pattern":"*"}""", $"turn-{turn}").Text("nothing to do");
            Assert.Equal("stop", (await RunDueAsync(h, session)).Finish);
        }

        Assert.DoesNotContain(session.Messages.SelectMany(m => m.ToolCalls), c => c.Status == KitsuneCode.Core.Conversation.ToolStatus.Denied);

        for (int i = 0; i < 5; i++)
        {
            h.Provider.ToolCall("glob", """{"pattern":"*"}""", $"call-{i}");
        }

        Assert.Equal("limit", (await RunDueAsync(h, session)).Finish);
        Assert.Equal("repeatLimit", Assert.Single(h.Sink.Of<LimitHit>()).Limit);
    }

    // ---- pending input
    [Fact]
    public async Task A_repeated_call_is_listed_with_its_mark_and_count_and_always_is_refused_for_it()
    {
        var pending = new PendingInput();
        var asking = pending.WrapPermission(null);
        var request = new PermissionRequest("glob", Same, "the same glob call", RepeatedCalls: 5);

        var answer = asking.AskAsync(request, TestContext.Current.CancellationToken);

        var item = Assert.Single(pending.List());
        Assert.Equal(5, (int)item.Details["repeatedCalls"]!);
        Assert.Throws<SessionException>(() => pending.Answer(item.Id, PendingAnswers.Permission("always")));
        Assert.False(answer.IsCompleted);
        pending.Answer(item.Id, PendingAnswers.Permission("allow"));
        Assert.Equal(PermissionAnswer.AllowOnce, await answer);
    }

    [Fact]
    public async Task An_ordinary_permission_still_accepts_always()
    {
        var pending = new PendingInput();
        var answer = pending.WrapPermission(null).AskAsync(new PermissionRequest("bash", Same, "bash", Remembers: "the bash tool"), TestContext.Current.CancellationToken);

        pending.Answer(pending.List().Single().Id, PendingAnswers.Permission("always"));

        Assert.Equal(PermissionAnswer.AlwaysAllow, await answer);
    }

    [Fact]
    public async Task A_coordinator_may_allow_a_childs_repeated_call_once_and_the_second_time_the_user_is_asked()
    {
        var prompt = new CountingPrompt(PermissionAnswer.AllowOnce);
        var gate = Gate(prompt);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None));
        Assert.Equal(0, prompt.Asked);
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None));
        Assert.Equal(1, prompt.Asked);
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Repeated("*.x"), null, CancellationToken.None));
        Assert.Equal(1, prompt.Asked);
    }

    [Fact]
    public async Task The_second_allow_is_refused_where_nobody_can_answer_and_a_user_who_says_no_stops_it()
    {
        var unattended = Gate(new CountingPrompt(PermissionAnswer.AllowOnce, canAsk: false));
        await unattended.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None);
        Assert.Equal(ChildAnswerGate.Verdict.UserDenied, await unattended.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None));

        var refusing = Gate(new CountingPrompt(PermissionAnswer.Deny));
        await refusing.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None);
        Assert.Equal(ChildAnswerGate.Verdict.UserDenied, await refusing.CheckAsync("c1", "build", Repeated("*"), null, CancellationToken.None));
    }

    private static AgentConfig Agent(int repeatLimit = 3) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": { "glob": "allow" }, "repeatLimit": {{repeatLimit}} }""", ConfigLoader.JsonOptions)!;

    private static (GatedToolBox Box, ToolContext Context, TempDir Dir) Box(IPermissionPrompt prompt, int repeatLimit = 3)
    {
        var dir = new TempDir();
        var agent = Agent(repeatLimit);
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker());
        return (new GatedToolBox(agent, tools, new SessionPermissions(), prompt), new ToolContext { WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c1" }, dir);
    }

    private static async Task<List<ToolResult>> CallAsync(GatedToolBox box, ToolContext context, int times, JsonElement? input = null)
    {
        var results = new List<ToolResult>();
        for (int i = 0; i < times; i++)
        {
            results.Add(await box.RunAsync("glob", input ?? Same, context, CancellationToken.None));
        }

        return results;
    }

    // ---- the agent loop
    private static SessionHarness Unattended() => new(paths =>
        File.WriteAllText(Path.Combine(paths.AgentsDir, "rep.json"), """{ "name": "rep", "systemPrompt": "s", "tools": { "glob": "allow" }, "repeatLimit": 3, "environment": false }"""));

    private static Task<RunResult> RunDueAsync(SessionHarness h, AgentSession session)
    {
        h.Time.Advance(TimeSpan.FromMinutes(1));
        return session.RunScheduledAsync(session.TakeDue()!, TestContext.Current.CancellationToken);
    }

    private static PendingInfo Repeated(string pattern) => new(
        "p1",
        PendingInfo.Permission,
        new JsonObject
        {
            ["tool"] = "glob", ["reason"] = "the same glob call", ["input"] = new JsonObject { ["pattern"] = pattern }, ["repeatedCalls"] = 5,
        },
        DateTimeOffset.UtcNow);

    private static ChildAnswerGate Gate(IPermissionPrompt prompt) =>
        new(JsonSerializer.Deserialize<AgentConfig>("""{ "name": "coordinator" }""", ConfigLoader.JsonOptions)!, prompt, new SessionPermissions());

    private sealed class ScriptedPrompt(params PermissionAnswer[] answers) : IPermissionPrompt
    {
        private readonly Queue<PermissionAnswer> _answers = new(answers);

        public List<PermissionRequest> Asked { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_answers.Dequeue());
        }
    }

    // ---- a coordinator and its child's repeated call
    private sealed class CountingPrompt(PermissionAnswer answer, bool canAsk = true) : IPermissionPrompt
    {
        public int Asked;

        public bool CanAsk => canAsk;

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(answer);
        }
    }
}
