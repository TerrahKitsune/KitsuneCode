using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>What <see cref="AgentStore"/> writes to an agent's file, and what it refuses.</summary>
public class AgentStoreTests
{
    private const string Build = """
        {
          "name": "build",
          "description": "Builds things",
          "tools": { "read": "allow", "bash": "ask", "mcp__files__*": "allow" },
          "externalPaths": "ask",
          "repeatLimit": 5
        }
        """;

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

        Assert.Equal(
            new Dictionary<string, Permission>
            {
                ["bash"] = Permission.Allow,
                ["mcp__files__*"] = Permission.Off,
                ["write"] = Permission.Ask,
                ["mcp__files__read"] = Permission.Deny,
            },
            Load(dir).Tools);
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

    [Fact]
    public void A_copy_keeps_every_key_as_written_and_changes_only_the_name_and_colour()
    {
        using var dir = new TempDir();
        dir.File("agents/build.json", """
            { "name": "build", "color": "#5fafff", "description": "Builds things", "tools": { "read": "allow" }, "repeatLimit": 5 }
            """);

        string file = AgentStore.Copy(Config(dir), "build", "review", "#ff8787");

        Assert.Equal(dir.Combine("agents", "review.json"), file);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal(["name", "color", "description", "tools", "repeatLimit"], root.Select(p => p.Key));
        Assert.Equal(("review", "#ff8787", "Builds things", 5), ((string)root["name"]!, (string)root["color"]!, (string)root["description"]!, (int)root["repeatLimit"]!));
        Assert.DoesNotContain("environment", File.ReadAllText(file));
        var loaded = Config(dir);
        Assert.Equal(Permission.Allow, loaded.Agent("review").Tools["read"]);
        Assert.Equal("#5fafff", loaded.Agent("build").Color);
    }

    [Fact]
    public void A_copy_without_a_colour_has_no_color_key_and_one_with_a_colour_gets_it()
    {
        using var dir = new TempDir();
        dir.File("agents/build.json", """{ "name": "build", "color": "#5fafff" }""");
        dir.File("agents/plain.json", """{ "name": "plain" }""");

        AgentStore.Copy(Config(dir), "build", "uncoloured", null);
        AgentStore.Copy(Config(dir), "plain", "coloured", "#87d75f");

        var config = Config(dir);
        Assert.Null(config.Agent("uncoloured").Color);
        Assert.DoesNotContain("color", File.ReadAllText(dir.Combine("agents", "uncoloured.json")));
        Assert.Equal("#87d75f", config.Agent("coloured").Color);
    }

    [Fact]
    public void A_jsonc_source_or_one_with_comments_copies_to_a_json_file_without_them()
    {
        using var dir = new TempDir();
        string jsonc = dir.File("agents/build.jsonc", "{\n  // mine\n  \"name\": \"build\",\n  \"repeatLimit\": 4,\n}\n");
        string commented = dir.File("agents/plain.json", "{ /* note */ \"name\": \"plain\" }");
        string clean = dir.File("agents/clean.json", """{ "name": "clean" }""");

        Assert.True(AgentStore.CopyLosesComments(jsonc));
        Assert.True(AgentStore.CopyLosesComments(commented));
        Assert.False(AgentStore.CopyLosesComments(clean));
        string file = AgentStore.Copy(Config(dir), "build", "copy", null);

        Assert.EndsWith("copy.json", file);
        Assert.DoesNotContain("mine", File.ReadAllText(file));
        Assert.Equal(4, Config(dir).Agent("copy").RepeatLimit);
    }

    [Fact]
    public void A_copy_of_an_agent_loaded_by_path_gets_absolute_paths_and_works_from_the_agents_folder()
    {
        using var dir = new TempDir();
        dir.File("elsewhere/prompt.md", "p");
        dir.File("elsewhere/hooks/loop.lua", "-- hook");
        Directory.CreateDirectory(dir.Combine("elsewhere", "skills"));
        Directory.CreateDirectory(dir.Combine("elsewhere", "more"));
        string source = dir.File("elsewhere/mine.json", """
            {
              "name": "mine",
              "systemPromptFile": "prompt.md",
              "compaction": { "promptFile": "prompt.md" },
              "skills": ["skills", { "folder": "more", "names": ["a"] }],
              "hooks": { "Stop": [ { "command": "lua hooks/loop.lua other/missing.lua" } ] }
            }
            """);
        var config = AgentFile.Add(Config(dir), source, out string name);

        AgentStore.Copy(config, name, "copy", null);

        string folder = dir.Combine("elsewhere");
        var copy = Config(dir).Agent("copy");
        Assert.Equal(Path.Combine(folder, "prompt.md"), copy.SystemPromptFile);
        Assert.Equal(Path.Combine(folder, "prompt.md"), copy.Compaction.PromptFile);
        Assert.Equal([Path.Combine(folder, "skills"), Path.Combine(folder, "more")], copy.Skills.Select(s => s.Folder));
        Assert.Equal(["a"], copy.Skills[1].Names!);
        Assert.Equal($"lua {Path.Combine(folder, "hooks", "loop.lua").Replace('\\', '/')} other/missing.lua", copy.Hooks["Stop"].Single().Command);
    }

    [Fact]
    public void A_copy_of_an_agent_in_the_agents_folder_keeps_its_relative_paths()
    {
        using var dir = new TempDir();
        dir.File("agents/prompt.md", "p");
        dir.File("agents/build.json", """{ "name": "build", "systemPromptFile": "prompt.md" }""");

        AgentStore.Copy(Config(dir), "build", "copy", null);

        Assert.Equal("prompt.md", Config(dir).Agent("copy").SystemPromptFile);
    }

    [Theory]
    [InlineData("", "A new agent needs a name.")]
    [InlineData("my agent", "An agent's name is letters, digits, - and _.")]
    [InlineData("sub/agent", "An agent's name is letters, digits, - and _.")]
    [InlineData("agent.json", "An agent's name is letters, digits, - and _.")]
    [InlineData("åsa", "An agent's name is letters, digits, - and _.")]
    [InlineData("BUILD", "There is an agent named 'build' already.")]
    [InlineData("stray", "stray.jsonc exists already in the agents folder.")]
    public void A_name_that_cant_be_used_is_refused_and_nothing_is_written(string name, string message)
    {
        using var dir = new TempDir();
        dir.File("agents/build.json", """{ "name": "build" }""");
        var config = Config(dir);

        // Written after loading, as a file added since kc last read the config.
        dir.File("agents/stray.jsonc", "{ \"name\": \"other\" }");
        var before = Directory.GetFiles(dir.Combine("agents")).Order().ToList();

        Assert.Equal(message, AgentStore.NameRefusal(config, name));
        Assert.Equal(message, Assert.Throws<AgentStoreException>(() => AgentStore.Copy(config, "build", name, null)).Message);
        Assert.Equal(before, Directory.GetFiles(dir.Combine("agents")).Order());
    }

    [Fact]
    public void A_good_name_is_not_refused()
    {
        using var dir = new TempDir();
        Assert.Null(AgentStore.NameRefusal(Config(dir), "Review_2-b"));
    }

    [Fact]
    public void An_agent_with_no_file_has_nothing_to_copy()
    {
        using var dir = new TempDir();
        dir.File("agents/build.json", """{ "name": "build" }""");
        var config = Config(dir);
        config.Agent("build").File = null;

        Assert.Equal("The agent build has no file to copy.", Assert.Throws<AgentStoreException>(() => AgentStore.Copy(config, "build", "copy", null)).Message);
    }

    [Fact]
    public void An_agent_whose_file_was_deleted_since_loading_loses_no_comments_and_its_copy_fails_as_a_file_error()
    {
        using var dir = new TempDir();
        string file = dir.File("agents/build.json", """{ "name": "build" }""");
        var config = Config(dir);
        File.Delete(file);

        Assert.False(AgentStore.CopyLosesComments(file));
        Assert.Throws<FileNotFoundException>(() => AgentStore.Copy(config, "build", "copy", null));
    }

    private static LoadedConfig Config(TempDir dir) => ConfigLoader.Load(new KitsunePaths(dir.Path));

    private static AgentConfig Load(TempDir dir) => Config(dir).Agent("build");
}
