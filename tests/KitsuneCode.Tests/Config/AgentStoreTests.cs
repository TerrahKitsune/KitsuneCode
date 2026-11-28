using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>What <see cref="AgentStore"/> writes to an agent's file, and what it refuses.</summary>
public class AgentStoreTests
{
    const string Build = """
        {
          "name": "build",
          "description": "Builds things",
          "tools": { "read": "allow", "bash": "ask", "mcp__files__*": "allow" },
          "externalPaths": "ask",
          "repeatLimit": 5
        }
        """;

    static AgentConfig Load(TempDir dir) => ConfigLoader.Load(new KitsunePaths(dir.Path)).Agent("build");

    [Fact]
    public void Setting_changing_and_removing_entries_loads_back()
    {
        using var dir = new TempDir();
        string file = dir.File("agents/build.json", Build);

        AgentStore.SetTool(file, "write", Permission.Ask);
        AgentStore.SetTool(file, "bash", Permission.Allow);
        AgentStore.SetTool(file, "read", null);
        AgentStore.SetTool(file, "mcp__files__*", Permission.Off);
        AgentStore.SetTool(file, "mcp__files__read", Permission.Deny);

        Assert.Equal(new Dictionary<string, Permission>
        {
            ["bash"] = Permission.Allow,
            ["mcp__files__*"] = Permission.Off,
            ["write"] = Permission.Ask,
            ["mcp__files__read"] = Permission.Deny,
        }, Load(dir).Tools);
    }

    [Fact]
    public void Other_keys_and_the_order_of_keys_and_entries_stay_as_they_were()
    {
        using var dir = new TempDir();
        string file = dir.File("agents/build.json", Build);

        AgentStore.SetTool(file, "bash", Permission.Deny);
        AgentStore.SetTool(file, "write", Permission.Allow);

        var agent = Load(dir);
        Assert.Equal(("Builds things", Permission.Ask, 5), (agent.Description, agent.ExternalPaths, agent.RepeatLimit));
        Assert.Equal(["read", "bash", "mcp__files__*", "write"], agent.Tools.Keys);
        string text = File.ReadAllText(file);
        Assert.True(text.IndexOf("\"description\"") < text.IndexOf("\"tools\"") && text.IndexOf("\"tools\"") < text.IndexOf("\"externalPaths\""));
        Assert.True(text.IndexOf("\"externalPaths\"") < text.IndexOf("\"repeatLimit\""));
    }

    [Fact]
    public void A_file_without_tools_gets_them_and_removing_from_it_writes_nothing()
    {
        using var dir = new TempDir();
        string file = dir.File("agents/build.json", """{ "name": "build" }""");

        AgentStore.SetTool(file, "read", null);
        Assert.Equal("""{ "name": "build" }""", File.ReadAllText(file));

        AgentStore.SetTool(file, "read", Permission.Allow);
        Assert.Equal(Permission.Allow, Load(dir).Tools["read"]);
    }

    [Fact]
    public void An_agent_loaded_by_path_is_written_to_its_own_file()
    {
        using var dir = new TempDir();
        string file = dir.File("elsewhere/mine.json", """{ "name": "mine", "tools": { "read": "allow" } }""");

        AgentStore.SetTool(file, "grep", Permission.Ask);

        var config = AgentFile.Add(ConfigLoader.Load(new KitsunePaths(dir.Path)), file, out string name);
        Assert.Equal(Permission.Ask, config.Agent(name).Tools["grep"]);
    }

    [Fact]
    public void A_jsonc_file_or_a_json_with_comments_is_refused_and_not_changed()
    {
        foreach (var (name, content, message) in new[]
        {
            ("build.jsonc", Build, "build.jsonc has comments: edit it by hand, or rename it to .json to manage it here"),
            ("build.json", "// mine\n" + Build, "build.json has comments that a change here would lose: edit it by hand, or rename it to .jsonc"),
        })
        {
            using var dir = new TempDir();
            string file = dir.File("agents/" + name, content);

            Assert.Equal(message, AgentStore.Refusal(file));
            Assert.Equal(message, Assert.Throws<AgentStoreException>(() => AgentStore.SetTool(file, "bash", Permission.Allow)).Message);
            Assert.Equal(content, File.ReadAllText(file));
        }
    }
}
