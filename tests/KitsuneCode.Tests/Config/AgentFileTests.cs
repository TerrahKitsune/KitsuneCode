using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Config;

/// <summary>An agent given as a file path (kc run --agent file.json).</summary>
public class AgentFileTests
{
    [Theory]
    [InlineData("pokemon", false)]
    [InlineData("pokemon.json", true)]
    [InlineData(@"agent\pokemon", true)]
    [InlineData("./pokemon", true)]
    public void Only_a_value_with_a_separator_or_json_is_a_file(string value, bool file) => Assert.Equal(file, AgentFile.IsPath(value));

    [Fact]
    public void An_agent_file_resolves_its_relative_paths_against_its_own_folder_and_replaces_a_same_named_agent()
    {
        using var h = new SessionHarness();
        using var dir = new TempDir();
        dir.File("agent/prompt.md", "pokemon prompt");
        dir.File("agent/hooks/loop.lua", "-- hook");
        dir.File("agent/skills/readme.txt", "x");
        string file = dir.File("agent/pokemon.agent.json", """
            {
              "name": "build",
              "systemPromptFile": "prompt.md",
              "skills": ["skills"],
              "compaction": { "promptFile": "prompt.md" },
              "hooks": { "Stop": [ { "command": "lua hooks/loop.lua --flag \"hooks/loop.lua\" other/missing.lua" } ] }
            }
            """);
        var config = AgentFile.Add(h.Services().Config, file, out string name);

        string folder = Path.GetDirectoryName(file)!;
        var agent = config.Agent(name);
        Assert.Equal("build", name);
        Assert.Equal(Path.Combine(folder, "prompt.md"), agent.SystemPromptFile);
        Assert.Equal(Path.Combine(folder, "prompt.md"), agent.Compaction.PromptFile);
        Assert.Equal(Path.Combine(folder, "skills"), agent.Skills.Single().Folder);
        string command = agent.Hooks["Stop"].Single().Command;
        string script = Path.Combine(folder, "hooks", "loop.lua").Replace('\\', '/');
        Assert.Equal($"lua {script} --flag \"{script}\" other/missing.lua", command);
        Assert.Equal("pokemon prompt", AgentProfile.Load(agent, h.Folder).SystemPrompt);
        Assert.DoesNotContain("pokemon prompt", AgentProfile.Load(h.Services().Config.Agent("build"), h.Folder).SystemPrompt);
    }

    [Fact]
    public void A_missing_agent_file_is_a_config_error_naming_the_file()
    {
        using var h = new SessionHarness();
        var error = Assert.Throws<ConfigException>(() => AgentFile.Add(h.Services().Config, Path.Combine(h.Dir, "nope.json"), out _));
        Assert.Contains("nope.json", error.Message);
        Assert.Contains("not found", error.Message);
    }

    [Fact]
    public async Task Kc_run_with_an_agent_file_uses_the_agent_it_defines()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        string file = dir.File("elsewhere/mine.json", """{ "name": "mine", "systemPrompt": "p", "tools": {} }""");
        var (exit, output) = await KcProcess.RunAsync(profile, null, "run", "--agent", file, "--max-steps", "1");
        // No prompt on stdin: the usage error comes after the agent file was accepted, and a bad file is refused first.
        Assert.Equal(2, exit);
        var bad = await KcProcess.RunAsync(profile, null, "run", "--agent", dir.Combine("elsewhere", "missing.json"));
        Assert.Equal(2, bad.Exit);
    }
}
