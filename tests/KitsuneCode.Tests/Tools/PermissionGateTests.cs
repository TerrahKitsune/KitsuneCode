using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.Sessions;

namespace KitsuneCode.Tests.Tools;

/// <summary>The gate: a tool's value, the project as the one boundary for the file tools and a bash workdir, folder and tool grants, .git writes.</summary>
public class PermissionGateTests
{
    [Fact]
    public async Task An_allow_tool_inside_the_project_never_asks()
    {
        var s = Start("""{ "write": "allow", "read": "allow", "glob": "allow" }""");
        using (s.Dir)
        {
            Assert.False((await Run(s, "write", new { filePath = "a.txt", content = "x" })).IsError);
            Assert.False((await Run(s, "read", new { filePath = "a.txt" })).IsError);
            Assert.False((await Run(s, "glob", new { pattern = "*" })).IsError);
            Assert.Empty(s.Prompt.Asked);
        }
    }

    [Fact]
    public async Task Outside_asks_and_always_allow_grants_the_folder_for_every_tool_but_not_a_sibling()
    {
        var s = Start("""{ "write": "allow", "read": "allow", "edit": "allow" }""", prompt: new Prompt(PermissionAnswer.AlwaysAllow));
        using (s.Dir)
        {
            File.WriteAllText(s.InOutside("g.txt"), "old");

            Assert.False((await Run(s, "write", new { filePath = s.InOutside(), content = "x" })).IsError);
            var asked = Assert.Single(s.Prompt.Asked);
            Assert.Equal([s.Outside], asked.Places);
            Assert.Contains(s.Outside, asked.Remembers);
            Assert.Contains("every tool", asked.Remembers);

            Assert.False((await Run(s, "read", new { filePath = s.InOutside("g.txt") })).IsError);
            Assert.False((await Run(s, "edit", new { filePath = s.InOutside("g.txt"), oldString = "old", newString = "new" })).IsError);
            Assert.Single(s.Prompt.Asked);

            var sibling = await Run(s, "read", new { filePath = Path.Combine(s.Outside, "..", "two", "h.txt") });
            Assert.True(sibling.Denied);
            Assert.Equal(2, s.Prompt.Asked.Count);
        }
    }

    [Fact]
    public async Task An_ask_tool_asks_every_time_until_always_allow_and_then_not_inside_the_project()
    {
        var s = Start("""{ "glob": "ask" }""", prompt: new Prompt(PermissionAnswer.AllowOnce, PermissionAnswer.AlwaysAllow));
        using (s.Dir)
        {
            await Run(s, "glob", new { pattern = "*" });
            await Run(s, "glob", new { pattern = "*.a" });
            await Run(s, "glob", new { pattern = "*.b" });
            await Run(s, "glob", new { pattern = "*.c" });

            Assert.Equal(2, s.Prompt.Asked.Count);
            Assert.Equal("the glob tool", s.Prompt.Asked[0].Remembers);
        }
    }

    [Fact]
    public async Task An_ask_tools_outside_path_prompts_once_and_always_allow_grants_the_folder_then_the_tool_asks_again_and_after_that_neither_does()
    {
        var s = Start("""{ "glob": "ask" }""", prompt: new Prompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.AlwaysAllow));
        using (s.Dir)
        {
            await Run(s, "glob", new { pattern = "*", path = s.Outside });
            var first = Assert.Single(s.Prompt.Asked);
            Assert.Contains("every tool", first.Remembers); // the folder only

            await Run(s, "glob", new { pattern = "*.x", path = s.Outside });
            Assert.Equal(2, s.Prompt.Asked.Count);
            Assert.Equal("the glob tool", s.Prompt.Asked[1].Remembers);

            await Run(s, "glob", new { pattern = "*.y", path = s.Outside });
            await Run(s, "glob", new { pattern = "*.z" });
            Assert.Equal(2, s.Prompt.Asked.Count);
        }
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git/hooks/pre-commit")]
    public async Task A_write_or_edit_under_dot_git_asks_even_when_allowed_and_inside_a_granted_folder_and_a_read_does_not(string relative)
    {
        var s = Start("""{ "write": "allow", "read": "allow" }""", prompt: new Prompt(PermissionAnswer.AllowOnce, PermissionAnswer.Deny));
        using (s.Dir)
        {
            string inProject = Path.Combine(s.Context.WorkingFolder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(inProject)!);

            Assert.False((await Run(s, "write", new { filePath = relative, content = "y" })).IsError);
            Assert.Single(s.Prompt.Asked);
            Assert.True(s.Prompt.Asked[0].InGit);
            Assert.Null(s.Prompt.Asked[0].Remembers);
            Assert.False((await Run(s, "read", new { filePath = relative })).IsError);
            Assert.Single(s.Prompt.Asked);

            // The same inside a folder granted for the session.
            s.Session.Grants.GrantFolder(s.Outside);
            string elsewhere = Path.Combine(s.Outside, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
            Assert.True((await Run(s, "write", new { filePath = elsewhere, content = "y" })).Denied);
            Assert.Equal(2, s.Prompt.Asked.Count);
            Assert.True(s.Prompt.Asked[1].InGit);
        }
    }

    [Fact]
    public async Task External_paths_deny_refuses_and_allow_runs()
    {
        var denying = Start("""{ "read": "allow" }""", externalPaths: "deny");
        using (denying.Dir)
        {
            File.WriteAllText(denying.InOutside(), "x");
            var result = await Run(denying, "read", new { filePath = denying.InOutside() });
            Assert.True(result.Denied);
            Assert.Contains("outside the working folder", result.Output);
            Assert.Empty(denying.Prompt.Asked);
        }
        var allowing = Start("""{ "read": "allow" }""", externalPaths: "allow");
        using (allowing.Dir)
        {
            File.WriteAllText(allowing.InOutside(), "x");
            Assert.False((await Run(allowing, "read", new { filePath = allowing.InOutside() })).IsError);
            Assert.Empty(allowing.Prompt.Asked);
        }
    }

    [Fact]
    public async Task An_allow_bash_command_and_an_allow_mcp_tool_naming_an_outside_path_run_without_asking()
    {
        var s = Start("""{ "bash": "allow", "mcp__srv__*": "allow" }""");
        using (s.Dir)
        {
            string target = s.InOutside("out.txt").Replace('\\', '/');

            var bash = await Run(s, "bash", new { command = $"echo hi > \"{target}\"; cat \"{target}\"; ls {s.Outside.Replace('\\', '/')}" });
            var mcp = await Run(s, "mcp__srv__open", new { path = s.InOutside() });

            Assert.False(bash.IsError);
            Assert.Equal("opened", mcp.Output);
            Assert.Empty(s.Prompt.Asked);
        }
    }

    [Theory]
    [InlineData("""{ "mcp__srv__*": "off", "mcp__srv__open": "allow" }""")]
    [InlineData("""{ "mcp__srv__*": "off", "mcp__srv__o*": "ask", "mcp__*": "allow" }""")]
    public async Task A_server_that_is_off_beats_every_other_entry_its_tools_are_not_offered_and_a_call_gets_the_off_error_without_asking(string tools)
    {
        var s = Start(tools);
        using (s.Dir)
        {
            Assert.Equal(Permission.Off, PermissionRules.For(JsonSerializer.Deserialize<Dictionary<string, Permission>>(tools, ConfigLoader.JsonOptions)!, "mcp__srv__open"));
            Assert.DoesNotContain("mcp__srv__open", s.Box.Definitions.Select(d => d.Name));

            var result = await Run(s, "mcp__srv__open", new { path = "x" });

            Assert.Equal(("mcp__srv__open is offline: the srv server is off for this agent.", true), (result.Output, result.IsError));
            Assert.Empty(s.Prompt.Asked);
        }
    }

    [Fact]
    public async Task A_bash_workdir_outside_asks_and_always_allow_grants_that_folder()
    {
        var s = Start("""{ "bash": "allow" }""", prompt: new Prompt(PermissionAnswer.AlwaysAllow));
        using (s.Dir)
        {
            Assert.False((await Run(s, "bash", new { command = "echo a", workdir = s.Outside })).IsError);
            Assert.Equal([s.Outside], Assert.Single(s.Prompt.Asked).Places);
            Assert.False((await Run(s, "bash", new { command = "echo b", workdir = s.Outside })).IsError);
            Assert.Single(s.Prompt.Asked);
        }
    }

    [Fact]
    public async Task An_ask_bash_asks_for_the_tool_whatever_paths_it_names_and_always_allow_covers_every_command()
    {
        var s = Start("""{ "bash": "ask" }""", prompt: new Prompt(PermissionAnswer.AlwaysAllow));
        using (s.Dir)
        {
            await Run(s, "bash", new { command = "echo one" });
            await Run(s, "bash", new { command = $"echo two > {s.InOutside().Replace('\\', '/')}" });

            var asked = Assert.Single(s.Prompt.Asked);
            Assert.Equal("the bash tool", asked.Remembers);
            Assert.Empty(asked.Places!);
        }
    }

    [Fact]
    public async Task A_headless_run_refuses_an_ask_tool_and_an_outside_path_with_the_reason_and_carries_on()
    {
        var s = Start("""{ "glob": "ask", "read": "allow" }""", attended: false);
        using (s.Dir)
        {
            File.WriteAllText(s.InOutside(), "x");

            var asked = await Run(s, "glob", new { pattern = "*" });
            var outside = await Run(s, "read", new { filePath = s.InOutside() });
            var inside = await Run(s, "read", new { filePath = Path.Combine(s.Context.WorkingFolder, "none.txt") });

            Assert.True(asked.Denied);
            Assert.Contains("nobody is attached to give it", asked.Output);
            Assert.Contains("Work inside the project", asked.Output);
            Assert.True(outside.Denied);
            Assert.Contains("nobody is attached", outside.Output);
            Assert.False(inside.Denied); // an ordinary failure, not a refusal
        }
    }

    [Fact]
    public async Task A_coordinators_approval_follows_childPermissions_and_its_always_allow_covers_another_child()
    {
        var prompt = new Prompt(PermissionAnswer.AlwaysAllow);
        var gate = Gate("""{ "bash": "ask", "write": "allow", "edit": "deny" }""", prompt);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", ChildRequest("write"), null, CancellationToken.None));
        Assert.Equal(ChildAnswerGate.Verdict.Refused, await gate.CheckAsync("c1", "build", ChildRequest("edit"), null, CancellationToken.None));
        Assert.Empty(prompt.Asked);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", ChildRequest("bash"), null, CancellationToken.None));
        Assert.Equal("the bash tool, for all of this session's children", Assert.Single(prompt.Asked).Remembers);
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c2", "build", ChildRequest("bash"), null, CancellationToken.None));
        Assert.Single(prompt.Asked);
    }

    [Fact]
    public async Task A_childs_place_outside_asks_the_coordinator_whatever_the_table_says_and_its_always_allow_grants_the_folder_for_all_children()
    {
        var prompt = new Prompt(PermissionAnswer.AlwaysAllow);
        var gate = Gate("""{ "write": "allow" }""", prompt);
        string folder = Path.Combine(Path.GetTempPath(), "kc-gate-" + Guid.NewGuid().ToString("N")[..6]);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", ChildRequest("write", folder), null, CancellationToken.None));
        Assert.Contains("every tool", Assert.Single(prompt.Asked).Remembers);
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c2", "build", ChildRequest("write", Path.Combine(folder, "sub")), null, CancellationToken.None));
        Assert.Single(prompt.Asked);
    }

    [Fact]
    public async Task A_coordinators_always_allow_for_a_form_covers_that_server_for_every_child_and_no_other_server()
    {
        var prompt = new Prompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.AllowOnce);
        var gate = Gate("""{ "elicitation": "ask" }""", prompt);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Form("who"), null, CancellationToken.None));
        Assert.Equal("forms from MCP server who, for all of this session's children", Assert.Single(prompt.Asked).Remembers);
        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c2", "build", Form("who"), null, CancellationToken.None));
        Assert.Single(prompt.Asked);

        Assert.Equal(ChildAnswerGate.Verdict.Allowed, await gate.CheckAsync("c1", "build", Form("other"), null, CancellationToken.None));
        Assert.Equal(2, prompt.Asked.Count);
        Assert.Contains("other", prompt.Asked[1].Remembers);
    }

    [Fact]
    public async Task A_childs_write_in_dot_git_always_asks_the_coordinator_and_has_nothing_to_remember()
    {
        var prompt = new Prompt(PermissionAnswer.AllowOnce, PermissionAnswer.AllowOnce);
        var gate = Gate("""{ "write": "allow" }""", prompt);
        var request = new PendingInfo("p1", PendingInfo.Permission, new JsonObject { ["tool"] = "write", ["reason"] = "write", ["input"] = new JsonObject(), ["places"] = new JsonArray(), ["inGit"] = true }, DateTimeOffset.UtcNow);

        await gate.CheckAsync("c1", "build", request, null, CancellationToken.None);
        await gate.CheckAsync("c1", "build", request, null, CancellationToken.None);

        Assert.Equal(2, prompt.Asked.Count);
        Assert.Null(prompt.Asked[0].Remembers);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static Setup Start(string toolsJson, string externalPaths = "ask", Prompt? prompt = null, bool attended = true)
    {
        var dir = new TempDir();
        var agent = JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": {{toolsJson}}, "externalPaths": "{{externalPaths}}", "repeatLimit": 0 }""", ConfigLoader.JsonOptions)!;
        prompt ??= new Prompt();
        var session = new SessionPermissions();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()).Append(new McpLikeTool()).ToList();
        IPermissionPrompt asks = attended ? prompt : new DenyingPermissionPrompt();
        var box = new GatedToolBox(agent, tools, session, asks);
        string work = Directory.CreateDirectory(dir.Combine("work")).FullName, outside = Directory.CreateDirectory(dir.Combine("elsewhere", "one")).FullName;
        Directory.CreateDirectory(dir.Combine("elsewhere", "two"));
        return new Setup(box, new ToolContext { WorkingFolder = work, SessionLogDir = dir.Combine("log"), ScratchDir = dir.Combine("scratch"), CallId = "c" }, dir, prompt, session, outside);
    }

    private static Task<ToolResult> Run(Setup s, string tool, object args) => s.Box.RunAsync(tool, Args(args), s.Context, CancellationToken.None);

    // ---- a coordinator answering for a child
    private static PendingInfo ChildRequest(string tool, params string[] places) => new(
        "p1",
        PendingInfo.Permission,
        new JsonObject
        {
            ["tool"] = tool, ["reason"] = tool, ["input"] = new JsonObject(), ["places"] = new JsonArray([.. places.Select(p => (JsonNode?)p)]),
        },
        DateTimeOffset.UtcNow);

    private static ChildAnswerGate Gate(string childPermissions, IPermissionPrompt prompt, SessionPermissions? permissions = null) =>
        new(JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "coordinator", "childPermissions": {{childPermissions}} }""", ConfigLoader.JsonOptions)!, prompt, permissions ?? new SessionPermissions());

    private static PendingInfo Form(string server) => new("p1", PendingInfo.Elicitation, new JsonObject { ["server"] = server, ["message"] = "Who are you?" }, DateTimeOffset.UtcNow);

    private sealed class Prompt(params PermissionAnswer[] answers) : IPermissionPrompt
    {
        private readonly Queue<PermissionAnswer> _answers = new(answers);

        public List<PermissionRequest> Asked { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : PermissionAnswer.Deny);
        }
    }

    /// <summary>A tool that takes a path argument the gate knows nothing about, as an MCP tool does.</summary>
    private sealed class McpLikeTool : ITool
    {
        public string Name => "mcp__srv__open";
        public string Description => "Opens something.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(new ToolResult("opened"));
    }

    private sealed record Setup(GatedToolBox Box, ToolContext Context, TempDir Dir, Prompt Prompt, SessionPermissions Session, string Outside)
    {
        public string InOutside(string name = "f.txt") => Path.Combine(Outside, name);
    }
}
