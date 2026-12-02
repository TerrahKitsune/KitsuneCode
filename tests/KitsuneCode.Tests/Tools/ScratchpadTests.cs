using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

/// <summary>The session's scratchpad: where it is, what is free in it, who else may reach it, and the temp folder not being free any more.</summary>
public class ScratchpadTests
{
    [Fact]
    public async Task Write_read_and_a_bash_workdir_in_the_scratchpad_do_not_ask()
    {
        var (box, context, dir, prompt) = Setup("""{ "write": "allow", "read": "allow", "bash": "allow" }""");
        using (dir)
        {
            string file = Path.Combine(context.ScratchDir!, "note.txt");

            Assert.False((await box.RunAsync("write", Args(new { filePath = file, content = "hi" }), context, CancellationToken.None)).IsError);
            Assert.Contains("hi", (await box.RunAsync("read", Args(new { filePath = file }), context, CancellationToken.None)).Output);
            Assert.False((await box.RunAsync("bash", Args(new { command = "echo ok", workdir = context.ScratchDir }), context, CancellationToken.None)).IsError);
            Assert.Empty(prompt.Asked);
        }
    }

    [Fact]
    public async Task A_bash_redirect_into_the_scratchpad_does_not_ask()
    {
        var (box, context, dir, prompt) = Setup("""{ "bash": "allow" }""");
        using (dir)
        {
            string target = Path.Combine(context.ScratchDir!, "out.txt").Replace('\\', '/');

            await box.RunAsync("bash", Args(new { command = $"echo hi > \"{target}\"" }), context, CancellationToken.None);

            Assert.Empty(prompt.Asked);
            Assert.True(File.Exists(Path.Combine(context.ScratchDir!, "out.txt")));
        }
    }

    [Fact]
    public async Task The_system_temp_folder_is_an_outside_path_like_any_other_for_the_file_tools()
    {
        var (box, context, dir, prompt) = Setup("""{ "write": "allow", "read": "allow" }""");
        using (dir)
        {
            string shared = Path.Combine(Path.GetTempPath(), "kc-not-free-" + Guid.NewGuid().ToString("N")[..8] + ".txt");

            var result = await box.RunAsync("write", Args(new { filePath = shared, content = "x" }), context, CancellationToken.None);

            Assert.True(result.Denied);
            Assert.Single(prompt.Asked);
            Assert.False(File.Exists(shared));
        }
    }

    [Fact]
    public async Task Git_Bash_tmp_is_the_windows_temp_folder_and_asks()
    {
        OnlyOn.Windows();
        var (box, context, dir, prompt) = Setup("""{ "write": "allow" }""");
        using (dir)
        {
            var result = await box.RunAsync("write", Args(new { filePath = "/tmp/kc-not-free.txt", content = "x" }), context, CancellationToken.None);

            Assert.True(result.Denied);
            Assert.Single(prompt.Asked);
            Assert.Contains(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), prompt.Asked[0].Reason, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_parent_reaches_its_childs_scratchpad_and_a_child_its_parents_or_a_strangers_asks()
    {
        string childScratch = string.Empty;
        var (box, context, dir, prompt) = Setup("""{ "write": "allow", "read": "allow" }""", childScratchpad: path => ToolsPathsInside(path, childScratch));
        using (dir)
        {
            childScratch = Directory.CreateDirectory(dir.Combine("logs", "child", "scratch")).FullName;
            string stranger = Directory.CreateDirectory(dir.Combine("logs", "stranger", "scratch")).FullName;

            var ok = await box.RunAsync("write", Args(new { filePath = Path.Combine(childScratch, "a.txt"), content = "from parent" }), context, CancellationToken.None);
            Assert.False(ok.IsError);
            Assert.Empty(prompt.Asked);

            // The same box as a child sees it: its own scratchpad is the child's, so the parent's and a stranger's are outside.
            var asChild = new ToolContext { WorkingFolder = context.WorkingFolder, SessionLogDir = context.SessionLogDir, ScratchDir = childScratch, CallId = "c2" };
            var (childBox, _, childDir, childPrompt) = Setup("""{ "write": "allow" }""");
            using (childDir)
            {
                var toParent = await childBox.RunAsync("write", Args(new { filePath = Path.Combine(context.ScratchDir!, "b.txt"), content = "x" }), asChild, CancellationToken.None);
                var toStranger = await childBox.RunAsync("write", Args(new { filePath = Path.Combine(stranger, "c.txt"), content = "x" }), asChild, CancellationToken.None);
                Assert.True(toParent.Denied);
                Assert.True(toStranger.Denied);
                Assert.Equal(2, childPrompt.Asked.Count);
            }
        }
    }

    // ---- the session
    [Fact]
    public void The_folder_exists_after_start_and_after_resume_and_the_environment_block_names_it()
    {
        using var h = new SessionHarness();
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            Assert.Equal(h.Paths.SessionScratchDir(id), session.ScratchDir);
            Assert.True(Directory.Exists(session.ScratchDir));
            Assert.Contains($"Scratchpad: {session.ScratchDir} (temporary files for this session; not part of the project)", session.Environment);
            Assert.Equal(["Date", "Working folder", "Scratchpad"], session.Environment!.Split('\n').Take(3).Select(l => l[..l.IndexOf(':')]));
            h.Store.AppendMessage(new KitsuneCode.Core.Conversation.Message { SessionId = id, Role = KitsuneCode.Core.Conversation.Role.User, AgentHash = "a", Model = new("local", "llama", "local"), Parts = { new KitsuneCode.Core.Conversation.TextPart { Text = "hi" } } });
        }
        Directory.Delete(h.Paths.SessionScratchDir(id));
        h.Store.UpdateSession(h.Store.GetSession(id)!);

        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        Assert.True(Directory.Exists(resumed.ScratchDir));
    }

    [Fact]
    public void Deleting_the_session_removes_the_scratchpad_with_its_log_folder()
    {
        using var h = new SessionHarness();
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            File.WriteAllText(Path.Combine(session.ScratchDir, "x.txt"), "x");
            h.Store.AppendMessage(new KitsuneCode.Core.Conversation.Message { SessionId = id, Role = KitsuneCode.Core.Conversation.Role.User, AgentHash = "a", Model = new("local", "llama", "local"), Parts = { new KitsuneCode.Core.Conversation.TextPart { Text = "hi" } } });
        }

        new SessionAdmin(h.Paths, h.Store).Delete(id);

        Assert.False(Directory.Exists(h.Paths.SessionScratchDir(id)));
        Assert.False(Directory.Exists(h.Paths.SessionLogDir(id)));
    }

    [Fact]
    public void A_parent_session_knows_its_childs_scratchpad_and_nobody_elses()
    {
        using var h = new SessionHarness();
        using var parent = h.NewSession();
        using var child = AgentSession.Create(h.Services(), h.Sink, h.Folder, null, null, parentId: parent.Id);
        using var stranger = h.NewSession();

        Assert.True(parent.IsChildScratchpad(Path.Combine(child.ScratchDir, "deep", "f.txt")));
        Assert.False(child.IsChildScratchpad(Path.Combine(parent.ScratchDir, "f.txt")));
        Assert.False(parent.IsChildScratchpad(Path.Combine(stranger.ScratchDir, "f.txt")));
        Assert.False(parent.IsChildScratchpad(Path.Combine(child.LogDir, "session.log")));
        Assert.False(parent.IsChildScratchpad(h.Folder));
    }

    [Fact]
    public async Task No_process_a_tool_starts_gets_a_temp_folder_of_kcs_making()
    {
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "t", "tools": { "bash": "allow" } }""", ConfigLoader.JsonOptions)!;
        var bash = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()).Single(t => t.Name == "bash");
        using var dir = new TempDir();
        var context = new ToolContext { WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c" };

        var result = await bash.ExecuteAsync(Args(new { command = "echo \"[$TMPDIR]\"" }), context, CancellationToken.None);

        Assert.DoesNotContain("kitsunecode/", result.Output.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static (GatedToolBox Box, ToolContext Context, TempDir Dir, CountingPrompt Prompt) Setup(string toolsJson, Func<string, bool>? childScratchpad = null, string externalPaths = "ask")
    {
        var dir = new TempDir();
        var agent = JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": {{toolsJson}}, "externalPaths": "{{externalPaths}}", "repeatLimit": 0 }""", ConfigLoader.JsonOptions)!;
        var prompt = new CountingPrompt(PermissionAnswer.Deny);
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker());
        var box = new GatedToolBox(agent, () => tools, new SessionPermissions(), prompt, childScratchpad: childScratchpad);
        string work = Directory.CreateDirectory(dir.Combine("work")).FullName, scratch = Directory.CreateDirectory(dir.Combine("logs", "me", "scratch")).FullName;
        return (box, new ToolContext { WorkingFolder = work, SessionLogDir = dir.Combine("logs", "me"), ScratchDir = scratch, CallId = "c1" }, dir, prompt);
    }

    private static bool ToolsPathsInside(string path, string folder) => folder.Length > 0 && Core.Tools.BuiltIn.ToolPaths.IsInside(path, folder);

    private sealed class CountingPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Asked { get; } = [];

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(answer);
        }
    }
}
