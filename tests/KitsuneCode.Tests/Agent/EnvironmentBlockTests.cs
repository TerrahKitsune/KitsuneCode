using System.Diagnostics;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Tests.Agent;

public class EnvironmentBlockTests
{
    static void Git(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
    }

    [Fact]
    public void Git_line_describes_repo_state()
    {
        using var dir = new TempDir();
        Assert.Equal("not a repository (no version control; deleted or overwritten files can't be restored)", EnvironmentBlock.GitLine(dir.Path));
        Git(dir.Path, "init", "-q", "-b", "work");
        Assert.Equal("repo, branch work, clean", EnvironmentBlock.GitLine(dir.Path));
        dir.File("a.txt", "a");
        dir.File("b.txt", "b");
        Assert.Equal("repo, branch work, 2 changed files", EnvironmentBlock.GitLine(dir.Path));
    }

    [Fact]
    public void Block_names_date_folder_system_and_shell()
    {
        using var dir = new TempDir();
        var block = EnvironmentBlock.Build(dir.Path, "Git Bash", new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero)).Split('\n');
        Assert.Equal("Date: 2026-11-22", block[0]);
        Assert.Equal($"Working folder: {dir.Path}", block[1]);
        Assert.Matches(@"^System: Windows 1[01] \(10\.0\.\d+\), shell: Git Bash$", block[2]);
        Assert.StartsWith("Git: not a repository", block[3]);
    }

    [Fact]
    public async Task The_block_ends_the_system_prompt_unless_the_agent_turns_it_off()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "quiet.json"), """{ "name": "quiet", "systemPrompt": "p", "environment": false }"""));
        h.Provider.Text("a").Text("b");
        using (var session = h.NewSession("build"))
        {
            await session.RunAsync("x", CancellationToken.None);
            Assert.Contains($"\n\nDate: ", h.Provider.Requests[0].SystemPrompt);
            Assert.EndsWith("Git: not a repository (no version control; deleted or overwritten files can't be restored)", h.Provider.Requests[0].SystemPrompt);
            Assert.Contains($"Working folder: {h.Folder}", h.Provider.Requests[0].SystemPrompt);
        }
        using (var quiet = h.NewSession("quiet"))
        {
            await quiet.RunAsync("x", CancellationToken.None);
            Assert.Equal("p", h.Provider.Requests[1].SystemPrompt);
        }
    }
}
