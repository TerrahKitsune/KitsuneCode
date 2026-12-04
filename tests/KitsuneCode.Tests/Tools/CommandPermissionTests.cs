using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.Sessions;
using KitsuneCode.Tests.Agent;
using ModelContextProtocol.Protocol;
using static KitsuneCode.Tests.Tools.CommandToolTests;

namespace KitsuneCode.Tests.Tools;

/// <summary>What a command's <c>path</c> arguments do to the permission decision: the rules of a path in <c>write</c>, and nothing else is asked.</summary>
public class CommandPermissionTests
{
    private const string ReadCommand = """
        "commands": { "peek": { "tool": "read", "arguments": { "file": { "type": "path" } }, "parameters": { "filePath": "{@file}" } } }
        """;

    [Fact]
    public async Task A_path_inside_the_project_scratchpad_or_a_granted_folder_runs_without_asking()
    {
        var prompt = new ScriptedPrompt();
        var (box, dir, context) = Box(Create(), prompt: prompt);
        using (dir)
        {
            Assert.False((await box.RunAsync("create_dir", Make("inside"), context, CancellationToken.None)).IsError);
            Assert.True(Directory.Exists(dir.Combine("inside")));

            string scratch = dir.Combine("scratch");
            Directory.CreateDirectory(scratch);
            var withScratch = new ToolContext { WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c2", ScratchDir = scratch };
            Assert.False((await box.RunAsync("create_dir", Make(Path.Combine(scratch, "made")), withScratch, CancellationToken.None)).IsError);
            Assert.True(Directory.Exists(Path.Combine(scratch, "made")));
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task A_path_outside_asks_naming_the_command_and_the_folder_and_always_allow_grants_the_folder_to_every_tool()
    {
        using var outside = new TempDir();
        using var elsewhere = new TempDir();
        var prompt = new ScriptedPrompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny);
        var (box, dir, context) = Box(Create("""{ "write": "allow" }"""), prompt: prompt);
        using (dir)
        {
            string target = Path.Combine(outside.Path, "new");
            var made = await box.RunAsync("create_dir", Make(target), context, CancellationToken.None);

            Assert.False(made.IsError, made.Output);
            Assert.True(Directory.Exists(target));
            var asked = Assert.Single(prompt.Asked);
            Assert.Equal("create_dir", asked.Tool);
            Assert.Contains("outside the working folder", asked.Reason);
            Assert.Equal([outside.Path], asked.Places);
            Assert.Contains(outside.Path, asked.Remembers);
            Assert.Contains("for every tool", asked.Remembers);

            // The folder is granted: another command call and a file tool in it do not ask; another folder does.
            Assert.False((await box.RunAsync("create_dir", Make(Path.Combine(outside.Path, "second")), context, CancellationToken.None)).IsError);
            var written = await box.RunAsync("write", JsonSerializer.SerializeToElement(new { filePath = Path.Combine(outside.Path, "f.txt"), content = "x" }), context, CancellationToken.None);
            Assert.False(written.IsError, written.Output);
            Assert.Single(prompt.Asked);

            var other = await box.RunAsync("create_dir", Make(Path.Combine(elsewhere.Path, "no")), context, CancellationToken.None);
            Assert.True(other.Denied);
            Assert.Equal(2, prompt.Asked.Count);
            Assert.False(Directory.Exists(Path.Combine(elsewhere.Path, "no")));
        }
    }

    [Fact]
    public async Task External_paths_deny_refuses_and_allow_runs_a_path_outside()
    {
        using var outside = new TempDir();
        var prompt = new ScriptedPrompt();
        var (denying, dir1, context1) = Box(Create(externalPaths: "deny"), prompt: prompt);
        var (allowing, dir2, context2) = Box(Create(externalPaths: "allow"), prompt: prompt);
        using (dir1) using (dir2)
        {
            var refused = await denying.RunAsync("create_dir", Make(Path.Combine(outside.Path, "a")), context1, CancellationToken.None);
            Assert.True(refused.Denied);
            Assert.Contains("the agent's configuration does not allow", refused.Output);
            Assert.False(Directory.Exists(Path.Combine(outside.Path, "a")));

            Assert.False((await allowing.RunAsync("create_dir", Make(Path.Combine(outside.Path, "b")), context2, CancellationToken.None)).IsError);
            Assert.True(Directory.Exists(Path.Combine(outside.Path, "b")));
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task Where_nobody_can_answer_a_path_outside_is_refused_with_the_gates_reason_and_the_next_call_carries_on()
    {
        using var outside = new TempDir();
        var (box, dir, context) = Box(Create());
        using (dir)
        {
            var refused = await box.RunAsync("create_dir", Make(Path.Combine(outside.Path, "a")), context, CancellationToken.None);

            Assert.True(refused.Denied);
            Assert.Contains("needs the user's approval, and nobody is attached to give it", refused.Output);
            Assert.False(Directory.Exists(Path.Combine(outside.Path, "a")));
            Assert.False((await box.RunAsync("create_dir", Make("fine"), context, CancellationToken.None)).IsError);
            Assert.True(Directory.Exists(dir.Combine("fine")));
        }
    }

    [Fact]
    public async Task A_path_under_a_git_folder_asks_even_inside_the_project_and_has_nothing_to_remember()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AllowOnce, PermissionAnswer.Deny);
        var (box, dir, context) = Box(Create(), prompt: prompt);
        using (dir)
        {
            Directory.CreateDirectory(dir.Combine(".git"));
            var made = await box.RunAsync("create_dir", Make(".git/hooks"), context, CancellationToken.None);

            Assert.False(made.IsError, made.Output);
            var asked = Assert.Single(prompt.Asked);
            Assert.True(asked.InGit);
            Assert.Null(asked.Remembers);

            var declined = await box.RunAsync("create_dir", Make(".git/other"), context, CancellationToken.None);
            Assert.True(declined.Denied);
            Assert.False(Directory.Exists(dir.Combine(".git", "other")));
        }
    }

    [Fact]
    public async Task The_prompt_names_the_command_with_the_models_arguments_and_not_the_wrapped_tools_text()
    {
        using var outside = new TempDir();
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny);
        var (box, dir, context) = Box(Create(), prompt: prompt);
        using (dir)
        {
            string target = Path.Combine(outside.Path, "x").Replace('\\', '/');
            await box.RunAsync("create_dir", Make(target), context, CancellationToken.None);

            var asked = Assert.Single(prompt.Asked);
            Assert.StartsWith($"create_dir dir={target} (outside the working folder:", asked.Reason);
            Assert.DoesNotContain("mkdir", asked.Reason);
            Assert.DoesNotContain("mkdir", PermissionText.Describe(asked.Tool, asked.Input, dir.Path));
        }
    }

    [Fact]
    public async Task A_command_around_a_read_only_tool_follows_the_read_rules_for_its_paths()
    {
        var prompt = new ScriptedPrompt();
        var (box, dir, context) = Box(CommandToolTests.Agent($$"""{ "name": "t", "externalPaths": "ask", {{ReadCommand}} }"""), prompt: prompt);
        using (dir)
        {
            string inGit = dir.File(".git/config", "[core]");
            using var logs = new TempDir();
            string logged = logs.File("tool-output/x.txt", "full output");
            context = new ToolContext { WorkingFolder = dir.Path, SessionLogDir = logs.Path, CallId = "c1" };

            Assert.False((await box.RunAsync("peek", JsonSerializer.SerializeToElement(new { file = inGit }), context, CancellationToken.None)).IsError);
            Assert.False((await box.RunAsync("peek", JsonSerializer.SerializeToElement(new { file = logged }), context, CancellationToken.None)).IsError);
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task A_command_around_bash_write_edit_or_an_mcp_tool_keeps_the_write_rules()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny, PermissionAnswer.Deny, PermissionAnswer.Deny);
        var (box, dir, context) = Box(
            CommandToolTests.Agent("""
            { "name": "t", "externalPaths": "ask", "commands": {
              "sh": { "tool": "bash", "arguments": { "file": { "type": "path" } }, "parameters": { "command": "cat {@file}" } },
              "put": { "tool": "write", "arguments": { "file": { "type": "path" } }, "parameters": { "filePath": "{@file}", "content": "x" } },
              "lua": { "tool": "mcp__lua__run", "arguments": { "file": { "type": "path" } }, "parameters": { "code": "{@file}" } } } }
            """),
            prompt: prompt);
        using (dir)
        {
            string inGit = dir.File(".git/config", "[core]");
            using var logs = new TempDir();
            string logged = logs.File("tool-output/x.txt", "full output");
            context = new ToolContext { WorkingFolder = dir.Path, SessionLogDir = logs.Path, CallId = "c1" };
            foreach (var command in new[] { "sh", "put" })
            {
                Assert.True((await box.RunAsync(command, JsonSerializer.SerializeToElement(new { file = inGit }), context, CancellationToken.None)).Denied);
            }

            Assert.Equal([true, true], prompt.Asked.Select(a => a.InGit));
            Assert.True((await box.RunAsync("sh", JsonSerializer.SerializeToElement(new { file = logged }), context, CancellationToken.None)).Denied);
            Assert.Equal(3, prompt.Asked.Count);
            Assert.Contains("outside the working folder", prompt.Asked[2].Reason);
        }
    }

    [Fact]
    public async Task A_coordinator_is_asked_for_a_childs_command_like_for_any_other_tool()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AllowOnce);
        var gate = new ChildAnswerGate(CommandToolTests.Agent("""{ "name": "coordinator" }"""), prompt, new SessionPermissions());
        var request = new PendingInfo(
            "p1",
            PendingInfo.Permission,
            new JsonObject
            {
                ["tool"] = "create_dir", ["reason"] = "create_dir (outside the working folder: C:/x)", ["input"] = new JsonObject { ["dir"] = "C:/x/new" },
                ["places"] = new JsonArray("C:/x"),
            },
            DateTimeOffset.UtcNow);

        var verdict = await gate.CheckAsync("c1", "builder", request, null, CancellationToken.None);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, verdict);
        var asked = Assert.Single(prompt.Asked);
        Assert.Contains("create_dir", asked.Input.GetProperty("asked").GetString());
        Assert.Contains("C:/x", asked.Remembers);
    }

    // ---- hooks, the log and the stored call see the command
    [Fact]
    public async Task A_pre_tool_use_hook_receives_the_commands_name_and_the_models_arguments_and_can_block_it()
    {
        using var h = new SessionHarness();
        string bash = ShellDetector.Detect().Path!;
        string hooks = Path.Combine(h.Dir, "hooks");
        Directory.CreateDirectory(hooks);
        string recorded = Path.Combine(hooks, "pre.json").Replace('\\', '/');
        string script = Path.Combine(hooks, "pre.sh");
        File.WriteAllText(script, $"#!/bin/bash\ncat > {recorded}\necho '{{\"hookSpecificOutput\":{{\"hookEventName\":\"PreToolUse\",\"permissionDecision\":\"deny\",\"permissionDecisionReason\":\"not now\"}}}}'\n");
        string hook = JsonSerializer.Serialize($"\"{bash}\" \"{script.Replace('\\', '/')}\"");
        File.WriteAllText(Path.Combine(h.Paths.AgentsDir, "hooked.json"), $$"""
            { "name": "hooked", "systemPrompt": "base", "tools": { "bash": "deny" }, "hooks": { "PreToolUse": [ { "match": "create_*", "command": {{hook}} } ] }, {{CreateDir}} }
            """);
        h.ToolBoxFactory = (profile, session) => new GatedToolBox(profile.Config, BuiltInTools.Create(profile.Config, ShellDetector.Detect(), session.FilesRead), session.Permissions, new DenyingPermissionPrompt());
        h.Provider.ToolCall("create_dir", """{"dir":"blocked"}""").Text("ok");
        using var session = h.NewSession("hooked");

        await session.RunAsync("go", CancellationToken.None);

        var call = h.Store.Messages(session.Id)[1].ToolCalls.Single();
        Assert.Equal(("create_dir", "not now", Core.Conversation.ToolStatus.Denied), (call.Tool, call.Output, call.Status));
        Assert.Equal("blocked", (string?)JsonNode.Parse(call.Input.GetRawText())!["dir"]);
        var input = JsonNode.Parse(File.ReadAllText(recorded))!;
        Assert.Equal(("PreToolUse", "create_dir", "blocked"), ((string?)input["hook_event_name"], (string?)input["tool_name"], (string?)input["tool_input"]!["dir"]));
        Assert.False(Directory.Exists(Path.Combine(h.Folder, "blocked")));
        Assert.Contains(h.Sink.Of<Core.Events.ToolStarted>(), e => e.Tool == "create_dir");
    }

    [Fact]
    public async Task An_elicitation_from_a_wrapped_mcp_tool_goes_to_the_normal_handler()
    {
        var handler = new RecordingElicitation();
        var fake = new SayingServer(async (server, request, ct) => (await server.ElicitAsync(request, ct)).Action);
        var (box, servers, _, dir, context, _) = await McpBox(Say, handler, fake);
        using (dir)
        await using (servers)
        {
            await box.PrepareAsync(CancellationToken.None);
            var result = await box.RunAsync("speak", JsonSerializer.SerializeToElement(new { words = "hi" }), context, CancellationToken.None);

            Assert.Equal("said <\"hi\"> accept", result.Output);
            Assert.Equal([("fake", "Which?")], handler.Asked);
            await fake.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_time_spent_on_a_form_does_not_count_against_the_servers_time_to_answer()
    {
        var handler = new RecordingElicitation { Takes = TimeSpan.FromMilliseconds(1500) };
        var fake = new SayingServer(async (server, request, ct) => (await server.ElicitAsync(request, ct)).Action);
        var (box, servers, _, dir, context, _) = await McpBox(Say, handler, fake, timeoutMs: 500);
        using (dir)
        await using (servers)
        {
            await box.PrepareAsync(CancellationToken.None);
            var result = await box.RunAsync("speak", JsonSerializer.SerializeToElement(new { words = "hi" }), context, CancellationToken.None);

            Assert.Equal("said <\"hi\"> accept", result.Output);
            await fake.DisposeAsync();
        }
    }

    private static AgentConfig Create(string tools = "{}", string externalPaths = "ask") =>
        CommandToolTests.Agent($$"""{ "name": "t", "tools": {{tools}}, "externalPaths": "{{externalPaths}}", {{CreateDir}} }""");

    private static JsonElement Make(string dir) => JsonSerializer.SerializeToElement(new { dir });

    private sealed class ScriptedPrompt(params PermissionAnswer[] answers) : IPermissionPrompt
    {
        private readonly Queue<PermissionAnswer> _answers = new(answers);

        public List<PermissionRequest> Asked { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : PermissionAnswer.Deny);
        }
    }

    // ---- an elicitation from the wrapped MCP tool
    private sealed class RecordingElicitation : IElicitationHandler
    {
        public List<(string Server, string Message)> Asked { get; } = [];

        public TimeSpan Takes { get; init; }

        public async ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            Asked.Add((server, request.Message));
            await Task.Delay(Takes, cancellationToken);
            return new ElicitResult { Action = "accept" };
        }
    }
}
