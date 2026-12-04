using System.Diagnostics;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Tests.Agent;

/// <summary>A session started by another one: the parent link, the line that names it, and ending when the parent does.</summary>
public class ChildSessionTests
{
    private const string KitsunePathsVariable = KitsuneCode.Core.Config.KitsunePaths.HomeVariable;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_parent_is_stored_with_the_child_and_listed_as_its_child()
    {
        using var h = new SessionHarness();
        using var parent = h.NewSession();
        using var child = AgentSession.Create(h.Services(), h.Sink, h.Folder, null, null, parent.Id);

        Assert.Equal(parent.Id, h.Store.GetSession(child.Id)!.ParentId);
        Assert.Null(h.Store.GetSession(parent.Id)!.ParentId);
        Assert.Equal([child.Id], h.Store.Children(parent.Id).Select(c => c.Id));
        Assert.Empty(h.Store.Children(child.Id));
    }

    [Fact]
    public async Task The_started_by_line_names_the_parent_while_the_session_runs_as_its_child_and_not_otherwise()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        string parentId;
        using (var parent = h.NewSession("plan"))
        {
            await parent.RunAsync("hello", CancellationToken.None);
            parentId = parent.Id;
        }
        string childId;
        using (var child = AgentSession.Create(h.Services(), h.Sink, h.Folder, null, null, parentId))
        {
            Assert.Contains($"Started by: session {parentId} (agent plan) started this session.", child.SystemPrompt);
            Assert.Contains("go to it, not to a person", child.SystemPrompt);
            h.Provider.Text("ok");
            await child.RunAsync("work", CancellationToken.None);
            childId = child.Id;
        }

        // A person who opens the stored child is its user: no line, though the parent link stays.
        using var opened = AgentSession.Resume(h.Services(), h.Sink, childId, null, null);
        Assert.DoesNotContain("Started by:", opened.SystemPrompt);
        Assert.Equal(parentId, h.Store.GetSession(childId)!.ParentId);
        opened.Dispose();

        // Its parent starting it again brings the line back.
        using var revived = AgentSession.Resume(h.Services(), h.Sink, childId, null, null, parentId);
        Assert.Contains($"Started by: session {parentId}", revived.SystemPrompt);

        using var plain = h.NewSession();
        Assert.DoesNotContain("Started by:", plain.SystemPrompt);
    }

    [Fact]
    public void Parent_needs_the_interactive_mode()
    {
        Assert.Contains("--cli-interactive", Assert.Throws<UsageException>(() => RunOptions.Parse(["--parent", "ses_x"])).Message);
        Assert.Equal("ses_x", RunOptions.Parse(["--cli-interactive", "--parent", "ses_x"]).Parent);
    }

    [Fact]
    public async Task An_interactive_run_ends_when_its_parent_is_gone()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        bool parentThere = true;
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null, () => parentThere);

        var running = run.RunAsync(string.Empty, "startup");
        await Task.Delay(500, Token);
        Assert.False(running.IsCompleted);
        parentThere = false;
        Assert.Equal(0, await running.WaitAsync(InteractiveRun.ParentCheckEvery + TimeSpan.FromSeconds(10), Token));
        Assert.Contains(h.Sink.Events, e => e is KitsuneCode.Core.Events.Notice n && n.Message.Contains("has ended"));
    }

    [Fact]
    public async Task A_child_process_ends_by_itself_when_its_parents_session_is_closed()
    {
        using var h = new SessionHarness();
        var parent = h.NewSession();
        using var kc = StartChild(h, parent.Id);
        string childId = await SessionIdAsync(kc);
        Assert.Equal(parent.Id, h.Store.GetSession(childId)!.ParentId);
        Assert.True(SessionLock.IsHeld(h.Paths.SessionLogDir(childId)));
        Assert.False(kc.HasExited);

        parent.Dispose(); // the parent's lock is released, as when its process goes
        await kc.WaitForExitAsync(Token).WaitAsync(InteractiveRun.ParentCheckEvery + Patience, Token);
        Assert.Equal(0, kc.ExitCode);
        Assert.False(SessionLock.IsHeld(h.Paths.SessionLogDir(childId)));
    }

    [Fact]
    public async Task A_child_process_ends_when_the_parent_process_is_killed()
    {
        using var h = new SessionHarness();

        // The parent is a kc process of its own, killed hard: nothing of its own cleanup runs.
        var parentProcess = StartKcInteractive(h);
        string parentId = await SessionIdAsync(parentProcess);
        using var kc = StartChild(h, parentId);
        string childId = await SessionIdAsync(kc);
        Assert.False(kc.HasExited);

        parentProcess.Kill(entireProcessTree: false);
        await parentProcess.WaitForExitAsync(Token);
        await kc.WaitForExitAsync(Token).WaitAsync(InteractiveRun.ParentCheckEvery + Patience, Token);
        Assert.Equal(0, kc.ExitCode);
        Assert.False(SessionLock.IsHeld(h.Paths.SessionLogDir(childId)));
        parentProcess.Dispose();
    }

    private static Process StartChild(SessionHarness h, string parentId)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), "run", "--cli-interactive", "--parent", parentId, "--cwd", h.Folder])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = h.Folder,
        };
        KitsuneCode.Tests.KcProcess.Utf8(start);
        start.Environment[KitsunePathsVariable] = h.Paths.Root;
        var kc = Process.Start(start)!;
        kc.StandardInput.Close();
        return kc;
    }

    private static async Task<string> SessionIdAsync(Process kc)
    {
        for (int i = 0; i < 200; i++)
        {
            string? line = await kc.StandardOutput.ReadLineAsync(Token).AsTask().WaitAsync(Patience, Token);
            if (line is null)
            {
                break;
            }

            if (JsonNode.Parse(line)?["type"]?.GetValue<string>() == "session")
            {
                return JsonNode.Parse(line)!["id"]!.GetValue<string>();
            }
        }
        throw new InvalidOperationException("kc printed no session event");
    }

    private static Process StartKcInteractive(SessionHarness h)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), "run", "--cli-interactive", "--cwd", h.Folder])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = h.Folder,
        };
        KitsuneCode.Tests.KcProcess.Utf8(start);
        start.Environment[KitsunePathsVariable] = h.Paths.Root;
        var kc = Process.Start(start)!;
        kc.StandardInput.Close();
        return kc;
    }
}
