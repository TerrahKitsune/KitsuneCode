using System.Diagnostics;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Platform;

public class LinuxTests
{
    [Fact]
    public void Shell_detection_picks_bash_from_the_path_split_on_colons_else_bin_bash()
    {
        var found = ShellDetector.DetectUnix(["/nowhere", "/opt/tools", "/usr/bin"], p => p.Replace('\\', '/') is "/usr/bin/bash" or "/opt/tools/bash");
        Assert.Equal((ShellKind.Bash, "/opt/tools/bash"), (found.Kind, found.Path?.Replace('\\', '/')));
        var fallback = ShellDetector.DetectUnix(["/nowhere"], _ => false);
        Assert.Equal((ShellKind.Bash, "/bin/bash"), (fallback.Kind, fallback.Path));
    }

    [Fact]
    public void The_distribution_comes_from_os_release()
    {
        Assert.Equal("Ubuntu 24.04", EnvironmentBlock.Distribution("PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nNAME=\"Ubuntu\"\nVERSION_ID=\"24.04\"\nID=ubuntu\n"));
        Assert.Equal("Arch Linux", EnvironmentBlock.Distribution("NAME='Arch Linux'\nPRETTY_NAME=\"Arch Linux\"\n"));
        Assert.Null(EnvironmentBlock.Distribution("ID=unknown\n"));
    }

    [Fact]
    public void The_environment_block_names_the_distribution_on_linux()
    {
        OnlyOn.Linux();
        string block = EnvironmentBlock.Build("/work", "bash", new ModelConfig { Provider = "p", Id = "m" }, ProviderType.OpenAI, null, DateTimeOffset.UtcNow);
        Assert.Matches(@"System: \S.* \(Linux \d+\.\d+\.\d+\), shell: bash", block);
    }

    [Fact]
    public void Any_absolute_path_is_a_path_and_drive_letters_and_the_msys_mapping_mean_nothing_on_linux()
    {
        OnlyOn.Linux();
        string work = "/work/project", temp = "/tmp";
        BashPathScan Scan(string command) => BashPathGuard.Scan(command, work, temp, ShellKind.Bash);

        Assert.Equal("/c/x", Assert.Single(Scan("ls /c/x").Outside)); // not C:\x
        Assert.Equal("/etc/passwd", Assert.Single(Scan("cat /etc/passwd").Outside));
        Assert.Equal("/work", Assert.Single(Scan("cd ..").Outside));
        Assert.Equal("/elsewhere/f", Assert.Single(Scan("echo x > /elsewhere/f").Outside));
        Assert.Equal("/elsewhere/f", Assert.Single(Scan("bash -c \"rm /elsewhere/f\"").Outside));
        Assert.Empty(Scan("ls /work/project/src ./x sub/y /tmp/a /dev/null").Outside);
        Assert.Empty(Scan("echo x > /dev/null 2>&1").Outside);
        Assert.Empty(Scan("echo C:/x D:\\y").Outside);
        Assert.Single(Scan("echo x > $OUT").Unresolvable);
    }

    [Fact]
    public void Paths_are_case_sensitive_and_slash_c_is_an_ordinary_folder()
    {
        OnlyOn.Linux();
        Assert.False(ToolPaths.IsInside("/work/Project/a", "/work/project"));
        Assert.True(ToolPaths.IsInside("/work/project/a", "/work/project"));
        Assert.Equal("/c/Users/x", ToolPaths.Resolve("/c/Users/x", "/work"));
    }

    [Fact]
    public async Task The_bash_tool_names_bash_on_linux_and_runs_a_command()
    {
        OnlyOn.Linux();
        using var dir = new TempDir();
        var tool = new BashTool(ShellDetector.Detect(), [], new OutputLimits());
        Assert.Contains("bash on Linux", tool.Description);
        Assert.DoesNotContain("C:/Users", tool.Description);
        var result = await tool.ExecuteAsync(System.Text.Json.JsonSerializer.SerializeToElement(new { command = "echo hi; echo err >&2" }),
            new ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" }, CancellationToken.None);
        Assert.Equal("hi\nerr", result.Output);
    }

    static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "); }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
    }

    static async Task<int[]> PidsOf(string marker)
    {
        for (int i = 0; i < 100; i++)
        {
            var found = Directory.EnumerateDirectories("/proc").Select(Path.GetFileName).Where(n => int.TryParse(n, out _))
                .Select(n => int.Parse(n!)).Where(pid =>
                {
                    try { return File.ReadAllText($"/proc/{pid}/cmdline") == $"sleep\0{marker}\0"; }
                    catch (IOException) { return false; }
                }).ToArray();
            if (found.Length > 0) return found;
            await Task.Delay(50);
        }
        return [];
    }

    [Fact]
    public async Task A_timeout_kills_the_whole_tree_of_a_command()
    {
        OnlyOn.Linux();
        string marker = "sleep 31" + Random.Shared.Next(100, 999);
        var shell = ShellDetector.Detect();
        var run = ShellRunner.RunAsync(shell, $"{marker} & {marker} & wait", "/tmp", TimeSpan.FromSeconds(2), [], CancellationToken.None);
        var pids = await PidsOf(marker.Replace("sleep ", ""));
        Assert.NotEmpty(pids);
        var result = await run;
        Assert.True(result.TimedOut);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(pids, Alive);
    }

    [Fact]
    public async Task Terminating_a_job_kills_the_tracked_tree_but_not_a_setsid_process()
    {
        OnlyOn.Linux();
        string suffix = Random.Shared.Next(100, 999).ToString();
        string tracked = "31" + suffix, detached = "32" + suffix;
        var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"sleep {tracked} & setsid sleep {detached} & wait");
        using var job = JobObject.Create(killOnClose: false);
        using var process = Process.Start(start)!;
        job.TryAdd(process);
        var trackedPids = await PidsOf(tracked);
        var detachedPids = await PidsOf(detached);
        Assert.NotEmpty(trackedPids);
        Assert.NotEmpty(detachedPids);

        job.Terminate();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(trackedPids, Alive);
        Assert.All(detachedPids, pid => Assert.True(Alive(pid), "the setsid process should survive"));
        foreach (int pid in detachedPids) using (var p = Process.GetProcessById(pid)) p.Kill();
    }
}
