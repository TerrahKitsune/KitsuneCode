using System.Diagnostics;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Tools;

public sealed class BashToolTests : IDisposable
{
    private static readonly ShellConfig GitBash = ShellDetector.Detect();
    private static readonly ShellConfig PowerShell = new() { Kind = ShellKind.PowerShell, Path = ShellDetector.PowerShellPath };
    private readonly TempDir _dir = new();

    private ToolContext Context => new() { SessionId = "s", WorkingFolder = _dir.Path, SessionLogDir = _dir.Combine("log"), CallId = "c" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Git_bash_runs_in_the_working_folder_with_utf8_and_coreutils()
    {
        OnlyOn.Windows();
        var result = await Run(GitBash, new { command = "pwd -W; echo 'héllo ✓'; echo err >&2; ls | wc -l" });
        Assert.False(result.IsError);
        var lines = result.Output.Split('\n');
        Assert.Equal(_dir.Path.Replace('\\', '/'), lines[0], ignoreCase: true);
        Assert.Equal("héllo ✓", lines[1]);
        Assert.Contains("err", lines);
    }

    [Fact]
    public async Task Exit_codes_and_workdir()
    {
        Directory.CreateDirectory(_dir.Combine("sub"));
        var result = await Run(GitBash, new { command = "basename \"$PWD\"; exit 4", workdir = "sub" });
        Assert.Equal("sub\n\n(Exit code 4)", result.Output);
        Assert.False(result.IsError);
    }

    [Fact]
    public async Task PowerShell_takes_quotes_and_semicolons()
    {
        OnlyOn.Windows();
        var result = await Run(PowerShell, new { command = "Write-Output \"a b\"; Write-Output 'c \"d\"'; (Get-Location).Path" });
        Assert.Equal($"a b\nc \"d\"\n{_dir.Path}", result.Output);
    }

    [Fact]
    public async Task Removed_environment_variables_are_not_inherited()
    {
        Environment.SetEnvironmentVariable("KC_TEST_REMOVE_ME", "present");
        try
        {
            var result = await Run(GitBash, new { command = "echo \"[$KC_TEST_REMOVE_ME]\"" }, envRemove: ["KC_TEST_REMOVE_ME"]);
            Assert.Equal("[]", result.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("KC_TEST_REMOVE_ME", null);
        }
    }

    [Fact]
    public async Task Timeout_kills_the_command_and_its_children()
    {
        string marker = "kc-timeout-" + Guid.NewGuid().ToString("N")[..8];
        var result = await Run(GitBash, new { command = $"echo started; sleep 300 & sleep 301; echo {marker}", timeout = 3000 });
        Assert.True(result.IsError);
        Assert.StartsWith("started", result.Output);
        Assert.Contains("timed out after 3000 ms", result.Output);
        await AssertNoSleepersAsync();
    }

    [Fact]
    public async Task Cancelling_kills_the_command_and_its_children()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cancellable(GitBash, new { command = "sleep 302 & sleep 303" }, cancel.Token));
        await AssertNoSleepersAsync();
    }

    [Fact]
    public async Task A_background_child_holding_the_pipe_does_not_block_the_result()
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await Run(GitBash, new { command = "echo hi; sleep 304 &" });
            Assert.False(result.IsError);
            Assert.StartsWith("hi", result.Output);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        }
        finally
        {
            foreach (var p in Process.GetProcessesByName("sleep").Where(p => CommandLine(p.Id)?.EndsWith(" 304") == true))
            {
                p.Kill();
            }
        }
    }

    [Fact]
    public async Task Huge_output_stays_bounded_in_memory_and_is_spilled_whole()
    {
        string spill = _dir.Combine("spill.txt");
        var result = await ShellRunner.RunAsync(GitBash, "seq 1 400000", _dir.Path, TimeSpan.FromMinutes(1), [], CancellationToken.None, spill);
        Assert.True(result.Output.Length < 1_000_000, $"kept {result.Output.Length} characters");
        Assert.StartsWith("1\n2\n", result.Output);
        Assert.EndsWith("400000\n", result.Output);
        Assert.Contains("the whole output is in " + spill, result.Output);
        var lines = File.ReadAllLines(spill);
        Assert.Equal(400000, lines.Length);
        Assert.Equal("400000", lines[^1]);
    }

    [Fact]
    public async Task Spilled_output_that_is_then_truncated_points_the_model_at_the_whole_output()
    {
        var result = await Run(GitBash, new { command = "seq 1 400000" });
        string spill = Path.Combine(_dir.Combine("log"), "tool-output", "c.full.txt");
        Assert.Equal(spill, result.FullOutputPath);

        var truncated = OutputTruncator.Apply(result, new OutputLimits(), _dir.Combine("log"), "c");
        Assert.Equal(spill, truncated.FullOutputPath);
        Assert.Contains(spill, truncated.Output);
        Assert.Equal(400000, File.ReadAllLines(spill).Length);
        Assert.False(File.Exists(Path.Combine(_dir.Combine("log"), "tool-output", "c.txt")));
    }

    [Fact]
    public void The_description_names_the_shell()
    {
        OnlyOn.Windows();
        Assert.Contains("Git Bash", new BashTool(GitBash, [], new OutputLimits()).Description);
        var ps = new BashTool(PowerShell, [], new OutputLimits()).Description;
        Assert.Contains("Windows PowerShell 5.1", ps);
        Assert.Contains("There is no `&&`", ps);
    }

    internal static string? CommandLine(int pid)
    {
        var start = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-Command", $"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine"])
        { RedirectStandardOutput = true, CreateNoWindow = true };
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output.Length == 0 ? null : output.Trim('"');
    }

    // Children of this test process that are Git's sleep.exe with the test durations.
    private static async Task AssertNoSleepersAsync()
    {
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var sleepers = Process.GetProcessesByName("sleep")
            .Where(p =>
            {
                try
                {
                    return p.MainModule?.FileName.Contains(@"\Git\", StringComparison.OrdinalIgnoreCase) == true;
                }
catch
{
    return false;
}
})
            .Where(p => CommandLine(p.Id) is { } line && (line.EndsWith(" 300") || line.EndsWith(" 301") || line.EndsWith(" 302") || line.EndsWith(" 303")))
            .ToList();
        Assert.Empty(sleepers);
    }

    private Task<ToolResult> Run(ShellConfig shell, object args, string[]? envRemove = null) => Cancellable(shell, args, CancellationToken.None, envRemove);

    private Task<ToolResult> Cancellable(ShellConfig shell, object args, CancellationToken cancellationToken, string[]? envRemove = null) =>
        new BashTool(shell, envRemove ?? [], new OutputLimits()).ExecuteAsync(JsonSerializer.SerializeToElement(args), Context, cancellationToken);
}
