using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Tools;

public class PermissionTests
{
    [Fact]
    public void Only_listed_tools_that_are_not_denied_are_offered()
    {
        var (box, _, dir) = Box(Agent("""{ "read": "allow", "g*": "deny" }"""));
        using (dir)
        {
            Assert.Equal(["read"], box.Definitions.Select(d => d.Name).Order());
        }
    }

    [Fact]
    public async Task A_denied_tool_is_not_offered_and_a_call_to_it_is_refused_like_a_tool_that_does_not_exist()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "deny", "read": "allow" }"""));
        using (dir)
        {
            Assert.DoesNotContain("glob", box.Definitions.Select(d => d.Name));
            var result = await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            Assert.True(result.IsError);
            Assert.StartsWith("Unknown tool 'glob'", result.Output);
            Assert.StartsWith("Unknown tool", (await box.RunAsync("bash", Args(new { command = "ls" }), context, CancellationToken.None)).Output);
        }
    }

    [Fact]
    public async Task External_paths_follow_the_agent_setting_but_the_log_folder_is_always_readable()
    {
        OnlyOn.Windows();
        var (box, context, dir) = Box(Agent("""{ "read": "allow" }""", externalPaths: "deny"));
        using (dir)
        {
            var outside = await box.RunAsync("read", Args(new { filePath = @"C:\Windows\win.ini" }), context, CancellationToken.None);
            Assert.True(outside.Denied);
            Assert.Contains("outside the working folder", outside.Output);
            string logged = dir.File("log/tool-output/x.txt", "full output");
            Assert.False((await box.RunAsync("read", Args(new { filePath = logged }), context, CancellationToken.None)).IsError);
        }
    }

    [Fact]
    public async Task The_log_folder_is_readable_but_not_writable()
    {
        var (box, context, dir) = Box(Agent("""{ "read": "allow", "write": "allow" }"""));
        using (dir)
        {
            context = new ToolContext { WorkingFolder = Directory.CreateDirectory(dir.Combine("work")).FullName, SessionLogDir = dir.Combine("log"), CallId = "c1" };

            // The temp folder is free for every tool, so the log folder sits outside it for this test.
            string logDir = Path.Combine(AppContext.BaseDirectory, "kc-logtest-" + Guid.NewGuid().ToString("N")[..8]);
            context = new ToolContext { WorkingFolder = context.WorkingFolder, SessionLogDir = logDir, CallId = "c1" };
            try
            {
                Directory.CreateDirectory(Path.Combine(logDir, "tool-output"));
                string logged = Path.Combine(logDir, "tool-output", "x.txt");
                File.WriteAllText(logged, "full output");
                Assert.False((await box.RunAsync("read", Args(new { filePath = logged }), context, CancellationToken.None)).IsError);
                var written = await box.RunAsync("write", Args(new { filePath = Path.Combine(logDir, "planted.txt"), content = "x" }), context, CancellationToken.None);
                Assert.Contains("outside the working folder", written.Output);
                Assert.False(File.Exists(Path.Combine(logDir, "planted.txt")));
            }
            finally
            {
                Directory.Delete(logDir, true);
            }
        }
    }

    [Fact]
    public async Task Ask_in_headless_mode_denies()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "ask" }"""));
        using (dir)
        {
            var result = await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            Assert.True(result.Denied);
            Assert.Contains("nobody is attached", result.Output);
        }
    }

    [Fact]
    public async Task Always_allow_lasts_for_the_session()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny);
        var session = new SessionPermissions();
        var (box, context, dir) = Box(Agent("""{ "glob": "ask" }""", repeatLimit: 0), prompt, session);
        using (dir)
        {
            await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            await box.RunAsync("glob", Args(new { pattern = "*.cs" }), context, CancellationToken.None);
            Assert.Single(prompt.Asked);
            var (other, _, dir2) = Box(Agent("""{ "glob": "ask" }"""), prompt, new SessionPermissions());
            using (dir2)
            {
                // Another session has its own answers: it asks again, and this time the user says no.
                Assert.True((await other.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None)).Denied);
                Assert.Equal(2, prompt.Asked.Count);
            }
        }
    }

    [Fact]
    public async Task Repeat_guard_trips_on_the_call_after_N_identical_ones()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "allow" }""", repeatLimit: 3));
        using (dir)
        {
            var results = new List<ToolResult>();
            for (int i = 0; i < 4; i++)
            {
                results.Add(await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None));
            }

            Assert.Equal([false, false, false, true], results.Select(r => r.Denied));
            Assert.Contains("identical to the previous 3", results[3].Output);
            Assert.False((await box.RunAsync("glob", Args(new { pattern = "*.x" }), context, CancellationToken.None)).Denied);
        }
    }

    [Fact]
    public async Task Large_output_is_truncated_and_saved()
    {
        var (box, context, dir) = Box(JsonSerializer.Deserialize<AgentConfig>("""{ "name": "t", "tools": { "bash": "allow" }, "output": { "maxLines": 10, "maxBytes": 51200 } }""", ConfigLoader.JsonOptions)!);
        using (dir)
        {
            var result = await box.RunAsync("bash", Args(new { command = "seq 1 100" }), context, CancellationToken.None);
            Assert.True(result.Truncated);
            Assert.StartsWith("1\n2\n3\n4\n5\n\n... 90 lines omitted ...\n\n96\n", result.Output);
            Assert.Contains("100 lines", result.Output);
            Assert.Equal(string.Join("\n", Enumerable.Range(1, 100)), File.ReadAllText(result.FullOutputPath!));
            Assert.StartsWith(context.SessionLogDir, result.FullOutputPath);
        }
    }

    private static AgentConfig Agent(string toolsJson, string externalPaths = "deny", int repeatLimit = 3) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": {{toolsJson}}, "externalPaths": "{{externalPaths}}", "repeatLimit": {{repeatLimit}} }""", ConfigLoader.JsonOptions)!;

    private static (GatedToolBox Box, ToolContext Context, TempDir Dir) Box(AgentConfig agent, IPermissionPrompt? prompt = null, SessionPermissions? session = null)
    {
        var dir = new TempDir();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker());
        var box = new GatedToolBox(agent, tools, session ?? new SessionPermissions(), prompt ?? new DenyingPermissionPrompt());
        return (box, new ToolContext { WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c1" }, dir);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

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
}
