using System.Diagnostics;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Tests.Agent;

[Collection("ui")]
public class SessionLockTests
{
    private static readonly TimeSpan ChildStartTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public void A_lock_is_held_until_it_is_disposed_and_probing_never_keeps_it()
    {
        using var dir = new TempDir();
        Assert.False(SessionLock.IsHeld(dir.Combine("s")));
        var held = SessionLock.TryAcquire(dir.Combine("s"));
        Assert.NotNull(held);
        Assert.True(SessionLock.IsHeld(dir.Combine("s")));
        Assert.Null(SessionLock.TryAcquire(dir.Combine("s")));
        held.Dispose();
        Assert.False(SessionLock.IsHeld(dir.Combine("s")));
        Assert.False(SessionLock.IsHeld(dir.Combine("s")));
        using var again = SessionLock.TryAcquire(dir.Combine("s"));
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_probe_landing_inside_an_acquire_does_not_make_a_free_session_look_taken()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("s");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, SessionLock.FileName), string.Empty);
        using var stop = new CancellationTokenSource();
        var prober = Task.Run(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    SessionLock.IsHeld(folder);
                }
            },
            CancellationToken.None);
        try
        {
            for (int i = 0; i < 300; i++)
            {
                using var taken = SessionLock.TryAcquire(folder);
                Assert.NotNull(taken);
            }
        }
        finally
        {
            stop.Cancel();
            await prober;
        }
    }

    [Fact]
    public async Task Opening_a_session_that_another_kc_has_open_is_refused_with_its_pid()
    {
        using var h = new SessionHarness();
        using var first = await StartedSession(h);

        var refused = Assert.Throws<SessionLockedException>(() => AgentSession.Resume(h.Services(), h.Sink, first.Id, null, null));
        Assert.Equal($"Session {first.Id} is open in another kc (pid {Environment.ProcessId}).", refused.Message);
        Assert.Equal(Environment.ProcessId, h.Store.GetSession(first.Id)!.LivePid);
    }

    [Fact]
    public async Task The_lock_is_released_on_dispose_and_the_session_opens_again()
    {
        using var h = new SessionHarness();
        string id;
        using (var first = await StartedSession(h))
        {
            id = first.Id;
        }

        Assert.False(SessionLock.IsHeld(h.Paths.SessionLogDir(id)));
        Assert.Null(h.Store.GetSession(id)!.LivePid);
        using var second = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.True(SessionLock.IsHeld(h.Paths.SessionLogDir(id)));
    }

    [Fact]
    public async Task Switching_session_releases_the_old_lock_and_takes_the_new_one()
    {
        using var h = new SessionHarness();
        string a, b;
        using (var one = await StartedSession(h))
        {
            a = one.Id;
        }

        using (var two = await StartedSession(h))
        {
            b = two.Id;
        }

        string processFolder = AppContext.BaseDirectory;
        try
        {
            using var host = new SessionHost(h.Services(), h.Sink);
            host.Open(a);
            Assert.True(SessionLock.IsHeld(h.Paths.SessionLogDir(a)));
            host.Open(b);
            Assert.False(SessionLock.IsHeld(h.Paths.SessionLogDir(a)));
            Assert.True(SessionLock.IsHeld(h.Paths.SessionLogDir(b)));
            var fresh = host.OpenNew(h.Folder);
            Assert.False(SessionLock.IsHeld(h.Paths.SessionLogDir(b)));
            Assert.True(SessionLock.IsHeld(h.Paths.SessionLogDir(fresh.Id)));
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    [Fact]
    public async Task Several_sessions_in_the_same_folder_are_fine()
    {
        using var h = new SessionHarness();
        using var first = await StartedSession(h);
        using var second = h.NewSession();
        Assert.Equal(first.WorkingFolder, second.WorkingFolder);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task A_refusal_names_the_session_in_the_refusal_helper_and_is_clear_when_free()
    {
        using var h = new SessionHarness();
        using var open = await StartedSession(h);
        Assert.Contains("open in another kc", SessionLock.Refusal(h.Paths, h.Store, open.Id));
        string id;
        using (var done = await StartedSession(h))
        {
            id = done.Id;
        }

        Assert.Null(SessionLock.Refusal(h.Paths, h.Store, id));
    }

    [Fact]
    public async Task Deleting_a_session_that_is_open_is_refused()
    {
        using var h = new SessionHarness();
        using var open = await StartedSession(h);
        int exit = await KitsuneCode.Cli.Commands.SessionCommands.RunAsync(h.Paths, ["sessions", "delete", open.Id]);
        Assert.Equal(ExitCode.Usage, exit);
        Assert.NotNull(h.Store.GetSession(open.Id));
    }

    [Fact]
    public async Task A_lock_held_by_another_process_refuses_and_dies_with_that_process()
    {
        using var h = new SessionHarness();
        string id;
        using (var first = await StartedSession(h))
        {
            id = first.Id;
        }

        using var child = HoldInChild(h.Paths.SessionLogDir(id));
        try
        {
            Assert.Throws<SessionLockedException>(() => AgentSession.Resume(h.Services(), h.Sink, id, null, null));
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            using var reopened = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
            Assert.Equal(Environment.ProcessId, reopened.Info.LivePid);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task<AgentSession> StartedSession(SessionHarness h)
    {
        h.Provider.Text("ok");
        var session = h.NewSession();
        await session.RunAsync("hello", CancellationToken.None);
        return session;
    }

    /// <summary>Starts a process that takes the lock the way kc does and sleeps, and waits until it holds it.</summary>
    private static Process HoldInChild(string lockDir)
    {
        Directory.CreateDirectory(lockDir);
        string path = Path.Combine(lockDir, SessionLock.FileName);
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-Command", $"$f = [IO.File]::Open('{path}', 'OpenOrCreate', 'ReadWrite', 'None'); Start-Sleep 120"]);
        }
        else
        {
            start = new ProcessStartInfo("bash", ["-c", $"exec 9>'{path}'; flock -n 9 && sleep 120"]);
        }

        start.CreateNoWindow = true;
        var child = Process.Start(start)!;
        var waited = Stopwatch.StartNew();
        while (!SessionLock.IsHeld(lockDir) && !child.HasExited && waited.Elapsed < ChildStartTimeout)
        {
            Thread.Sleep(50); // a PowerShell child can take a while to start on a busy machine
        }

        if (SessionLock.IsHeld(lockDir))
        {
            return child;
        }

        string outcome = child.HasExited
            ? $"exited with code {child.ExitCode}"
            : $"was still starting after {waited.Elapsed.TotalSeconds:F0} s";
        if (!child.HasExited)
        {
            child.Kill(entireProcessTree: true);
        }

        child.Dispose();
        throw new Xunit.Sdk.XunitException($"the child never took the lock: it {outcome}");
    }
}
