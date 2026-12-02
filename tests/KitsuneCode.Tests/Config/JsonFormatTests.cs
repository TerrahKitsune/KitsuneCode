using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Config;

/// <summary>
/// Reading is lenient and the extension says who owns a file: a <c>.json</c> file with comments or trailing commas loads (a write drops
/// them), a <c>.jsonc</c> file is the user's, and one name with both extensions is refused.
/// </summary>
public class JsonFormatTests
{
    private const string Agent = """{ "name": "{name}", "systemPrompt": "hi" }""";

    [Fact]
    public void A_json_file_with_comments_and_trailing_commas_loads()
    {
        using var dir = new TempDir();
        dir.File("config.json", "{\n  \"retries\": 4, // why\n}\n");
        dir.File("mcp.json", """{ "servers": {}, }""");
        dir.File("agents/a.json", "// mine\n" + Agent.Replace("{name}", "a"));

        var config = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.Equal(4, config.App.Retries);
        Assert.Equal("a", config.Agent("a").Name);
    }

    [Fact]
    public void A_jsonc_file_may_have_comments()
    {
        using var dir = new TempDir();
        dir.File("config.jsonc", "// a header\n{ \"retries\": 5 }\n");
        dir.File("mcp.jsonc", "{ /* none yet */ \"servers\": {} }");
        dir.File("agents/a.jsonc", "// mine\n" + Agent.Replace("{name}", "a"));

        var config = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.Equal(5, config.App.Retries);
        Assert.Equal("a", config.Agent("a").Name);
    }

    [Fact]
    public void The_same_name_with_both_extensions_is_refused_naming_both()
    {
        using var dir = new TempDir();
        dir.File("config.json", "{}");
        dir.File("config.jsonc", "{}");
        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Contains("config.json", e.File + e.Message);
        Assert.Contains("config.jsonc", e.File + e.Message);

        using var agents = new TempDir();
        agents.File("agents/a.json", Agent.Replace("{name}", "a"));
        agents.File("agents/a.jsonc", Agent.Replace("{name}", "b"));
        var twin = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(agents.Path)));
        Assert.Contains("a.json", twin.File + twin.Message);
        Assert.Contains("a.jsonc", twin.File + twin.Message);

        using var providers = new TempDir();
        providers.File("providers/p.json", """{ "connection": { "type": "anthropic" } }""");
        providers.File("providers/p.jsonc", """{ "connection": { "type": "anthropic" } }""");
        Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(providers.Path)));
    }

    [Fact]
    public void First_run_writes_config_json_without_a_header_or_providers_and_never_a_jsonc()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);

        var created = FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });

        Assert.True(File.Exists(dir.Combine("config.json")));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.jsonc", SearchOption.AllDirectories));
        string text = File.ReadAllText(dir.Combine("config.json"));
        Assert.DoesNotContain("//", text);
        Assert.DoesNotContain("providers", text);
        Assert.DoesNotContain("\"models\"", text);
        Assert.True(Directory.Exists(dir.Combine("providers")));
        Assert.Contains(dir.Combine("config.json"), created);
        var config = ConfigLoader.Load(paths);
        Assert.Empty(config.App.Providers);
        Assert.Null(config.App.DefaultModelName);
        Assert.Empty(FirstRunSetup.Ensure(paths, () => throw new InvalidOperationException("must not detect again")));

        // an existing config of either name is left alone: no second file appears
        using var user = new TempDir();
        user.File("config.jsonc", "// mine\n{}");
        FirstRunSetup.Ensure(new KitsunePaths(user.Path), () => new ShellConfig());
        Assert.False(File.Exists(user.Combine("config.json")));
    }

    [Theory]
    [InlineData("agent.json", "")]
    [InlineData("agent.jsonc", "// c\n")]
    [InlineData("agent.json", "// a comment in a .json file is skipped\n")]
    public void An_agent_file_in_each_format_loads_with_the_agent_option(string file, string header)
    {
        using var dir = new TempDir();
        string path = dir.File(file, header + Agent.Replace("{name}", "solo"));
        var loaded = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.True(AgentFile.IsPath(file));
        var config = AgentFile.Add(loaded, path, out string name);
        Assert.Equal("solo", name);
        Assert.Equal("solo", config.Agent("solo").Name);
    }
}
