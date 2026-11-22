using System.Diagnostics;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;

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
        var block = EnvironmentBlock.Build(dir.Path, "Git Bash", new ModelConfig { Provider = "llama", Id = "local", Name = "Qwen 3.8 27B" }, ProviderType.OpenAI, new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero)).Split('\n');
        Assert.Equal("Date: 2026-11-22", block[0]);
        Assert.Equal($"Working folder: {dir.Path}", block[1]);
        Assert.Matches(@"^System: Windows 1[01] \(10\.0\.\d+\), shell: Git Bash$", block[2]);
        Assert.Equal("Model: You are Qwen 3.8 27B, running on llama.cpp.", block[3]);
        Assert.StartsWith("Git: not a repository", block[4]);
    }

    [Theory]
    [InlineData("Qwen 3.8 27B", "local", ProviderType.OpenAI, "You are Qwen 3.8 27B, running on llama.cpp.")]
    [InlineData(null, "local", ProviderType.OpenAI, "You are local, running on llama.cpp.")]
    [InlineData("Claude Opus 5.5", "claude-opus-5-5", ProviderType.Anthropic, "You are Claude Opus 5.5, running on Anthropic.")]
    [InlineData(null, "claude-opus-5-5", ProviderType.Anthropic, "You are claude-opus-5-5, running on Anthropic.")]
    public void Model_line_names_the_model_or_its_id_and_the_provider_kind(string? name, string id, ProviderType provider, string expected) =>
        Assert.Equal(expected, EnvironmentBlock.ModelLine(new ModelConfig { Provider = "p", Id = id, Name = name }, provider));

    [Fact]
    public async Task Switching_model_rebuilds_the_model_line()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace(
            "\"providers\": {", "\"providers\": {\n    \"anthropic\": { \"type\": \"anthropic\", \"apiKey\": \"{env:KC_TEST_UNUSED_KEY}\" },").Replace(
            "\"models\": {", "\"models\": {\n    \"opus\": { \"provider\": \"anthropic\", \"id\": \"claude-opus-5-5\", \"name\": \"Claude Opus 5.5\" },")));
        h.Provider.Text("a").Text("b");
        using var session = h.NewSession("build", "local");
        await session.RunAsync("x", CancellationToken.None);
        session.SwitchModel("opus");
        await session.RunAsync("y", CancellationToken.None);

        Assert.Contains("\nModel: You are Qwen 3.8 27B, running on llama.cpp.\nGit: ", h.Provider.Requests[0].SystemPrompt);
        Assert.Contains("\nModel: You are Claude Opus 5.5, running on Anthropic.\nGit: ", h.Provider.Requests[1].SystemPrompt);
        Assert.DoesNotContain("Qwen", h.Provider.Requests[1].SystemPrompt);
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
