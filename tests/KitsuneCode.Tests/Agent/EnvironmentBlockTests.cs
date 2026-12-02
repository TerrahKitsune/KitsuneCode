using System.Diagnostics;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Agent;

public class EnvironmentBlockTests
{
    [Fact]
    public void A_git_that_takes_too_long_is_not_reported_as_missing()
    {
        using var dir = new TempDir();
        Git(dir.Path, "init", "-q", "-b", "work");

        string line = EnvironmentBlock.GitLine(dir.Path, TimeSpan.FromMilliseconds(1));

        Assert.Contains("took longer", line);
        Assert.DoesNotContain("not available", line);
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
    public void Git_line_names_a_detached_head_and_counts_changes_from_one_status_call()
    {
        using var dir = new TempDir();
        Git(dir.Path, "init", "-q", "-b", "work");
        Git(dir.Path, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "--allow-empty", "-m", "first");
        Git(dir.Path, "checkout", "-q", "--detach");
        dir.File("a.txt", "a");

        Assert.Equal("repo, branch (detached HEAD), 1 changed files", EnvironmentBlock.GitLine(dir.Path));
    }

    [Fact]
    public void Git_does_not_run_a_command_the_repository_config_names()
    {
        using var dir = new TempDir();
        Git(dir.Path, "init", "-q", "-b", "work");
        Git(dir.Path, "config", "core.fsmonitor", "echo ran > fsmonitor-ran");
        string marker = Path.Combine(dir.Path, "fsmonitor-ran");

        EnvironmentBlock.GitLine(dir.Path);

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Block_names_date_folder_system_and_shell()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        var block = EnvironmentBlock.Build(dir.Path, "Git Bash", new ModelConfig { Provider = "llama", Id = "local", Name = "Qwen 3.8 27B" }, ProviderType.OpenAI, null, new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero)).Split('\n');
        Assert.Equal("Date: 2026-11-22", block[0]);
        Assert.Equal($"Working folder: {dir.Path}", block[1]);
        Assert.Matches(@"^System: Windows 1[01] \(10\.0\.\d+\), shell: Git Bash$", block[2]);
        Assert.Equal("Model: You are Qwen 3.8 27B, running on llama.cpp.", block[3]);
        Assert.StartsWith("Git: not a repository", block[4]);
    }

    [Theory]
    [InlineData("Qwen 3.8 27B", "Server-Model", "local", ProviderType.OpenAI, "You are Qwen 3.8 27B, running on llama.cpp.")]
    [InlineData(null, "Qwen3.8-27B-UD-Q4_K_M", "local", ProviderType.OpenAI, "You are Qwen3.8-27B-UD-Q4_K_M, running on llama.cpp.")]
    [InlineData(null, null, "local", ProviderType.OpenAI, "unspecified model, running on llama.cpp.")]
    [InlineData("  ", " ", "local", ProviderType.OpenAI, "unspecified model, running on llama.cpp.")]
    [InlineData("Claude Opus 5.5", null, "claude-opus-5-5", ProviderType.Anthropic, "You are Claude Opus 5.5, running on Anthropic.")]
    [InlineData(null, null, "claude-opus-5-5", ProviderType.Anthropic, "You are claude-opus-5-5, running on Anthropic.")]
    public void Model_line_takes_the_configured_name_then_the_loaded_model_then_the_anthropic_id(string? name, string? loaded, string id, ProviderType provider, string expected) =>
        Assert.Equal(expected, EnvironmentBlock.ModelLine(new ModelConfig { Provider = "p", Id = id, Name = name }, provider, loaded));

    [Fact]
    public async Task Switching_model_rebuilds_the_model_line()
    {
        using var h = new SessionHarness(paths =>
        {
            SessionHarness.EditLlama(paths, text => text.Replace("\"id\": \"local\",", "\"id\": \"local\", \"name\": \"Qwen 3.8 27B\","));
            SessionHarness.AddProviderFile(paths, "anthropic", """
                { "connection": { "type": "anthropic", "apiKey": "{env:KC_TEST_UNUSED_KEY}" },
                  "models": { "opus": { "id": "claude-opus-5-5", "name": "Claude Opus 5.5" } } }
                """);
        });
        h.Provider.Text("a").Text("b");
        using var session = h.NewSession("build", "llama/local");
        await session.RunAsync("x", CancellationToken.None);
        session.SwitchModel("anthropic/opus");
        await session.RunAsync("y", CancellationToken.None);

        Assert.Contains("\nModel: You are Qwen 3.8 27B, running on llama.cpp.\nGit: ", h.Provider.Requests[0].SystemPrompt);
        Assert.Contains("\nModel: You are Claude Opus 5.5, running on Anthropic.\nGit: ", h.Provider.Requests[1].SystemPrompt);
        Assert.DoesNotContain("Qwen", h.Provider.Requests[1].SystemPrompt);
    }

    [Fact]
    public async Task Without_a_configured_name_the_model_line_names_what_the_server_has_loaded()
    {
        using var h = Unnamed("Qwen3.8-27B-UD-Q4_K_M");
        h.Provider.Text("a");
        using var session = h.NewSession("build", "llama/local");
        await session.RunAsync("x", CancellationToken.None);

        Assert.Contains("\nModel: You are Qwen3.8-27B-UD-Q4_K_M, running on llama.cpp.\nGit: ", h.Provider.Requests[0].SystemPrompt);
    }

    [Fact]
    public void A_configured_name_wins_and_the_server_is_not_asked()
    {
        using var h = new SessionHarness(paths => SessionHarness.EditLlama(paths, text => text.Replace("\"id\": \"local\",", "\"id\": \"local\", \"name\": \"Qwen 3.8 27B\", \"vision\": false,")));
        h.Provider.LoadedModel = "Server-Model";
        using var session = h.NewSession("build", "llama/local");

        Assert.Contains("Model: You are Qwen 3.8 27B, running on llama.cpp.", session.Environment);
        Assert.Equal(0, h.Provider.Lookups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_nothing_names_the_model_the_line_says_unspecified_and_never_the_alias(bool lookupFails)
    {
        using var h = Unnamed(null, lookupFails);
        h.Provider.Text("a");
        using var session = h.NewSession("build", "llama/local");
        await session.RunAsync("x", CancellationToken.None);

        Assert.Contains("\nModel: unspecified model, running on llama.cpp.\nGit: ", h.Provider.Requests[0].SystemPrompt);
        Assert.DoesNotContain("You are local", h.Provider.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task A_slow_lookup_does_not_block_the_session_and_the_block_updates_when_it_answers()
    {
        using var h = Unnamed("Slow-Model");
        var release = new TaskCompletionSource();
        h.Provider.LookupWait = release.Task;
        h.Provider.Text("a");
        using var session = h.NewSession("build", "llama/local");

        Assert.Contains("unspecified model", session.Environment);
        release.SetResult();
        await session.LoadedModelLookup;
        Assert.Contains("You are Slow-Model, running on llama.cpp.", session.Environment);

        // A run waits for a lookup still in flight, so its first request already names the model.
        using var h2 = Unnamed("Slow-Model");
        var release2 = new TaskCompletionSource();
        h2.Provider.LookupWait = release2.Task;
        h2.Provider.Text("a");
        using var second = h2.NewSession("build", "llama/local");
        var run = second.RunAsync("x", CancellationToken.None);
        release2.SetResult();
        await run;
        Assert.Contains("You are Slow-Model, running", h2.Provider.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task The_server_is_asked_once_per_model_and_a_failed_lookup_is_not_retried()
    {
        using var h = Unnamed(null, lookupFails: true);
        h.Provider.Text("a").Text("b");
        using var session = h.NewSession("build", "llama/local");
        await session.RunAsync("x", CancellationToken.None);
        session.SwitchAgent("build");
        session.RefreshEnvironment();
        h.Provider.LookupFails = false;
        h.Provider.LoadedModel = "Late-Model";
        await session.RunAsync("y", CancellationToken.None);

        Assert.Equal(1, h.Provider.Lookups);
        Assert.Contains("unspecified model", h.Provider.Requests[1].SystemPrompt);

        session.SwitchModel("llama/other");
        await session.LoadedModelLookup;
        Assert.Equal(2, h.Provider.Lookups);
        Assert.Contains("You are Late-Model, running on llama.cpp.", session.Environment);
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

    private static void Git(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
    }

    private static SessionHarness Unnamed(string? loadedModel, bool lookupFails = false)
    {
        var h = new SessionHarness(paths => SessionHarness.AddModel(paths, "other", """{ "id": "other" }"""));
        h.Provider.LoadedModel = loadedModel;
        h.Provider.LookupFails = lookupFails;
        return h;
    }
}
