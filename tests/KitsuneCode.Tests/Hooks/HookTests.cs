using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Hooks;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Hooks;

/// <summary>Hooks as small Git Bash scripts that record their input and print a canned answer.</summary>
public class HookTests
{
    private static readonly string Bash = ShellDetector.Detect().Path!;

    [Fact]
    public async Task PreToolUse_deny_reaches_the_model_as_the_result()
    {
        using var h = Harness(h => $$"""
            { "PreToolUse": [ { "match": "ec*", "command": {{Json(Script(h, "pre", $"cat > {Input(h, "pre")}; echo '{{\"hookSpecificOutput\":{{\"hookEventName\":\"PreToolUse\",\"permissionDecision\":\"deny\",\"permissionDecisionReason\":\"not now\"}}}}'"))}} } ] }
            """);
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("ok");
        using var session = h.NewSession("hooked");
        await session.RunAsync("go", CancellationToken.None);

        var call = h.Store.Messages(session.Id)[1].ToolCalls.Single();
        Assert.Equal(("not now", Core.Conversation.ToolStatus.Denied, true), (call.Output, call.Status, call.HookChanged));
        var input = JsonNode.Parse(File.ReadAllText(Input(h, "pre")))!;
        Assert.Equal(("PreToolUse", "echo", "hi", "call-1", "hooked", "llama/local"), ((string?)input["hook_event_name"], (string?)input["tool_name"],
            (string?)input["tool_input"]!["text"], (string?)input["tool_use_id"], (string?)input["agent"], (string?)input["model"]));
        Assert.Equal(session.Id, (string?)input["session_id"]);
        Assert.Equal(h.Folder, (string?)input["cwd"]);
    }

    [Fact]
    public async Task PostToolUse_text_is_appended_and_matchers_filter()
    {
        using var h = Harness(h => $$"""
            { "PostToolUse": [
                { "match": "echo", "command": {{Json(Script(h, "post", $"cat > {Input(h, "post")}; echo '{{\"hookSpecificOutput\":{{\"hookEventName\":\"PostToolUse\",\"additionalContext\":\"REMINDER\"}}}}'"))}} },
                { "match": "mcp__*", "command": {{Json(Script(h, "never", "echo '{\"hookSpecificOutput\":{\"additionalContext\":\"WRONG\"}}'"))}} } ] }
            """);
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("ok");
        using var session = h.NewSession("hooked");
        await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("echo: hi\n\nREMINDER", h.Store.Messages(session.Id)[1].ToolCalls.Single().Output);
        var input = JsonNode.Parse(File.ReadAllText(Input(h, "post")))!;
        Assert.Equal("echo: hi", (string?)input["tool_response"]!["llmContent"]![0]!["text"]);
    }

    [Fact]
    public async Task Stop_continue_sends_the_reason_once_per_stop_hook_active()
    {
        using var h = Harness(h => $$"""
            { "Stop": [ { "command": {{Json(Script(h, "stop", $"cat >> {Input(h, "stop")}; echo >> {Input(h, "stop")}; grep -q '\"stop_hook_active\":true' {Input(h, "stop")} || echo '{{\"decision\":\"block\",\"reason\":\"keep going\"}}'"))}} } ] }
            """);
        h.Provider.Text("first", finish: "length").Text("second");
        using var session = h.NewSession("hooked");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(2, result.Totals.Steps);
        var messages = h.Store.Messages(session.Id);
        Assert.Equal("keep going", messages[2].Text);
        Assert.True(messages[2].Synthetic);
        var inputs = File.ReadAllLines(Input(h, "stop")).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal([false, true], inputs.Select(i => (bool)i["stop_hook_active"]!));
        Assert.Equal(("first", "length"), ((string?)inputs[0]["last_assistant_message"], (string?)inputs[0]["finish_reason"]));
        Assert.Equal((131072, 32768), ((int)inputs[0]["context_window"]!, (int)inputs[0]["max_output_tokens"]!));
        Assert.True((long)inputs[0]["context_tokens"]! > 0);
    }

    [Fact]
    public async Task Stop_continue_stops_at_the_limit()
    {
        using var h = Harness(h => $$"""{ "Stop": [ { "command": {{Json(Script(h, "always", "echo '{\"decision\":\"block\",\"reason\":\"again\"}'"))}} } ] }""");
        for (int i = 0; i <= AgentSession.MaxStopContinues; i++)
        {
            h.Provider.Text($"reply {i}");
        }

        using var session = h.NewSession("hooked");
        var result = await session.RunAsync("go", CancellationToken.None);
        Assert.Equal(AgentSession.MaxStopContinues + 1, result.Totals.Steps);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("Stop hook asked to continue"));
    }

    [Fact]
    public async Task SessionStart_context_lands_in_the_prompt()
    {
        using var h = Harness(h => $$"""{ "SessionStart": [ { "command": {{Json(Script(h, "start", $"cat > {Input(h, "start")}; echo '{{\"hookSpecificOutput\":{{\"hookEventName\":\"SessionStart\",\"additionalContext\":\"You are on route 104.\"}}}}'"))}} } ] }""");
        h.Provider.Text("ok");
        using var session = h.NewSession("hooked");
        await session.StartAsync("startup", CancellationToken.None);
        await session.RunAsync("go", CancellationToken.None);
        Assert.StartsWith("base prompt\n\nYou are on route 104.\n\nDate: ", h.Provider.Requests[0].SystemPrompt);
        Assert.Equal("startup", (string?)JsonNode.Parse(File.ReadAllText(Input(h, "start")))!["source"]);
    }

    [Fact]
    public async Task Exit_2_blocks_with_stderr_while_failures_and_timeouts_are_ignored()
    {
        using var dir = new TempDir();
        var log = new FileLog(dir.Combine("hooks.log"));
        string Hook(string name, string body)
        {
            string path = dir.File(name + ".sh", "#!/bin/bash\n" + body + "\n").Replace('\\', '/');
            return $"\"{Bash}\" \"{path}\"";
        }
        var agent = new AgentConfig
        {
            Name = "a",
            Hooks = new()
            {
                ["PreToolUse"] = [new HookConfig { Command = Hook("exit2", "echo 'nope, said stderr' >&2; exit 2") }],
                ["PostToolUse"] = [
                    new HookConfig { Command = Hook("fail", "echo boom >&2; exit 1") },
                    new HookConfig { Command = Hook("slow", "sleep 30"), TimeoutMs = 500 },
                    new HookConfig { Command = Hook("garbage", "echo not json") },
                    new HookConfig { Command = Hook("ok", "echo '{\"hookSpecificOutput\":{\"additionalContext\":\"kept\"}}'") }
                ],
            },
        };
        var runner = new HookRunner(agent, log);
        var blocked = await runner.RunAsync("PreToolUse", new JsonObject(), "x", CancellationToken.None);
        Assert.Equal((true, "nope, said stderr"), (blocked.Block, blocked.Reason));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var post = await runner.RunAsync("PostToolUse", new JsonObject(), "x", CancellationToken.None);
        Assert.Equal((false, "kept"), (post.Block, post.AdditionalContext));
        Assert.True(watch.ElapsedMilliseconds < 10000);
        string text = File.ReadAllText(log.Path);
        Assert.Contains("failed: boom", text);
        Assert.Contains("timed out after 500 ms", text);
        Assert.Contains("isn't JSON", text);
    }

    [Fact]
    public async Task A_hook_that_ignores_a_large_input_still_answers_in_the_working_folder()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        string work = Directory.CreateDirectory(dir.Combine("work")).FullName;
        string path = dir.File("pwd.sh", "#!/bin/bash\necho \"{\\\"hookSpecificOutput\\\":{\\\"additionalContext\\\":\\\"$(pwd -W)\\\"}}\"\n").Replace('\\', '/');
        var agent = new AgentConfig { Name = "a", Hooks = new() { ["PostToolUse"] = [new HookConfig { Command = $"\"{Bash}\" \"{path}\"", TimeoutMs = 20000 }] } };
        var runner = new HookRunner(agent, new FileLog(dir.Combine("hooks.log")), () => work);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await runner.RunAsync("PostToolUse", new JsonObject { ["big"] = new string('x', 4_000_000) }, "x", CancellationToken.None);
        Assert.Equal(work.Replace('\\', '/'), outcome.AdditionalContext, ignoreCase: true);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task A_background_child_holding_the_pipe_does_not_lose_the_decision()
    {
        using var dir = new TempDir();
        string path = dir.File("deny.sh", "#!/bin/bash\necho '{\"hookSpecificOutput\":{\"permissionDecision\":\"deny\",\"permissionDecisionReason\":\"not this\"}}'\nsleep 23 &\n").Replace('\\', '/');
        var agent = new AgentConfig { Name = "a", Hooks = new() { ["PreToolUse"] = [new HookConfig { Command = $"\"{Bash}\" \"{path}\"", TimeoutMs = 20000 }] } };
        var runner = new HookRunner(agent, new FileLog(dir.Combine("hooks.log")));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await runner.RunAsync("PreToolUse", new JsonObject(), "x", CancellationToken.None);

        Assert.Equal((true, "not this"), (outcome.Block, outcome.Reason));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("kitsune C:/a b/x.lua", "kitsune", "C:/a b/x.lua")]
    [InlineData("\"C:\\Program Files\\x.exe\" -f y", "C:\\Program Files\\x.exe", "-f y")]
    [InlineData("tool", "tool", "")]
    public void Commands_split_into_program_and_arguments(string command, string file, string arguments) =>
        Assert.Equal((file, arguments), HookRunner.SplitCommand(command));

    [Theory]
    [InlineData("echo 'not json'", "isn't JSON")]
    [InlineData("sleep 30", "timed out")]
    [InlineData("echo boom >&2; exit 1", "exited with code 1")]
    [InlineData("echo '[1]'", "isn't an object")]
    [InlineData("echo null", "isn't an object")]
    public async Task A_PreToolUse_hook_that_cannot_decide_blocks_the_call(string body, string reason)
    {
        using var h = Harness(h => $$"""
            { "PreToolUse": [ { "command": {{Json(Script(h, "pre", body))}}, "timeoutMs": 500 } ] }
            """);
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("ok");
        using var session = h.NewSession("hooked");
        await session.RunAsync("go", CancellationToken.None);

        var call = h.Store.Messages(session.Id)[1].ToolCalls.Single();
        Assert.Equal(Core.Conversation.ToolStatus.Denied, call.Status);
        Assert.Contains(reason, call.Output);
    }

    [Fact]
    public async Task A_PreToolUse_hook_that_cannot_start_blocks_the_call_but_other_hooks_that_cannot_start_do_not()
    {
        using var h = Harness(h => """
            { "PreToolUse": [ { "command": "\"C:/no/such/program.exe\"" } ], "PostToolUse": [ { "command": "\"C:/no/such/program.exe\"" } ] }
            """);
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("ok");
        using var session = h.NewSession("hooked");
        await session.RunAsync("go", CancellationToken.None);

        var call = h.Store.Messages(session.Id)[1].ToolCalls.Single();
        Assert.Equal(Core.Conversation.ToolStatus.Denied, call.Status);
        Assert.Contains("could not start", call.Output);
    }

    [Fact]
    public async Task A_hook_that_writes_a_decision_of_the_wrong_kind_says_nothing_instead_of_failing_the_run()
    {
        using var h = Harness(h => $$"""
            { "PostToolUse": [ { "command": {{Json(Script(h, "post", "echo '{\"decision\": true, \"hookSpecificOutput\": {\"additionalContext\": 5}}'"))}} } ] }
            """);
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("ok");
        using var session = h.NewSession("hooked");

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Equal("echo: hi", h.Store.Messages(session.Id)[1].ToolCalls.Single().Output);
    }

    /// <summary>Writes a hook script and returns the command line that runs it.</summary>
    private static string Script(SessionHarness h, string name, string body)
    {
        string path = Path.Combine(h.Dir, "hooks", name + ".sh");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/bash\n" + body.Replace("\r\n", "\n") + "\n");
        return $"\"{Bash}\" \"{path.Replace('\\', '/')}\"";
    }

    private static string Input(SessionHarness h, string name) => Path.Combine(h.Dir, "hooks", name + ".json").Replace('\\', '/');

    /// <summary>A harness whose build agent gets <paramref name="hooks"/> (event → list of hook JSON objects).</summary>
    private static SessionHarness Harness(Func<SessionHarness, string> hooks, string tools = """{ "echo": "allow" }""")
    {
        var h = new SessionHarness();
        File.WriteAllText(Path.Combine(h.Paths.AgentsDir, "hooked.json"), $$"""
            { "name": "hooked", "systemPrompt": "base prompt", "tools": {{tools}}, "hooks": {{hooks(h)}} }
            """);
        h.Tools.Add(new EchoTool());
        return h;
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public System.Text.Json.JsonElement Parameters => System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(System.Text.Json.JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }
}
