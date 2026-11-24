using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Config;

/// <summary>Honest JSON: a <c>.json</c> config file is strict, a <c>.jsonc</c> one may have comments, never both names.</summary>
public class JsonFormatTests
{
    const string Config = """{ "providers": { "llama": { "type": "openai", "baseUrl": "http://x/v1" } }, "models": { "local": { "provider": "llama", "id": "local" } } }""";
    const string Commented = "// a header\n" + Config + "\n";
    const string Agent = """{ "name": "{name}", "systemPrompt": "hi" }""";

    [Fact]
    public void A_json_file_with_a_comment_is_refused_naming_the_file_and_line_and_the_fix()
    {
        using var dir = new TempDir();
        dir.File("config.json", "{\n  \"retries\": 3, // why\n  \"models\": {}\n}\n");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.EndsWith("config.json", e.File);
        Assert.Contains("line 2", e.Message);
        Assert.Contains("rename it to .jsonc to keep comments", e.Message);
    }

    [Fact]
    public void A_json_file_with_a_trailing_comma_is_refused_too()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", """{ "servers": {}, }""");
        Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
    }

    [Fact]
    public void A_jsonc_file_may_have_comments()
    {
        using var dir = new TempDir();
        dir.File("config.jsonc", Commented);
        dir.File("mcp.jsonc", "{ /* none yet */ \"servers\": {} }");
        dir.File("agents/a.jsonc", "// mine\n" + Agent.Replace("{name}", "a"));

        var config = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.Equal("local", config.App.Models.Keys.Single());
        Assert.Equal("a", config.Agent("a").Name);
    }

    [Fact]
    public void The_same_name_with_both_extensions_is_refused_naming_both()
    {
        using var dir = new TempDir();
        dir.File("config.json", Config);
        dir.File("config.jsonc", Commented);
        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Contains("config.json", e.File + e.Message);
        Assert.Contains("config.jsonc", e.File + e.Message);

        using var agents = new TempDir();
        agents.File("config.json", Config);
        agents.File("agents/a.json", Agent.Replace("{name}", "a"));
        agents.File("agents/a.jsonc", Agent.Replace("{name}", "b"));
        var twin = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(agents.Path)));
        Assert.Contains("a.json", twin.File + twin.Message);
        Assert.Contains("a.jsonc", twin.File + twin.Message);
    }

    [Fact]
    public void First_run_writes_config_jsonc_with_its_header_and_the_files_without_comments_as_json()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);

        var created = FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });

        Assert.True(File.Exists(dir.Combine("config.jsonc")));
        Assert.False(File.Exists(dir.Combine("config.json")));
        Assert.StartsWith("// KitsuneCode configuration", File.ReadAllText(dir.Combine("config.jsonc")));
        Assert.True(File.Exists(dir.Combine("mcp.json")));
        Assert.All(Directory.GetFiles(dir.Combine("agents")), f => Assert.EndsWith(".json", f));
        Assert.Contains(dir.Combine("config.jsonc"), created);
        Assert.NotNull(ConfigLoader.Load(paths));
        Assert.Empty(FirstRunSetup.Ensure(paths, () => throw new InvalidOperationException("must not detect again")));

        // an existing config.json is left alone, no second file appears
        using var old = new TempDir();
        old.File("config.json", Config);
        FirstRunSetup.Ensure(new KitsunePaths(old.Path), () => new ShellConfig());
        Assert.False(File.Exists(old.Combine("config.jsonc")));
    }

    [Theory]
    [InlineData("agent.json", "")]
    [InlineData("agent.jsonc", "// c\n")]
    public void An_agent_file_in_each_format_loads_with_agent_option(string file, string header)
    {
        using var dir = new TempDir();
        dir.File("config.json", Config);
        string path = dir.File(file, header + Agent.Replace("{name}", "solo"));
        var loaded = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.True(AgentFile.IsPath(file));
        var config = AgentFile.Add(loaded, path, out string name);
        Assert.Equal("solo", name);
        Assert.Equal("solo", config.Agent("solo").Name);
    }

    [Fact]
    public void An_agent_file_option_with_a_comment_in_a_json_file_is_refused()
    {
        using var dir = new TempDir();
        dir.File("config.json", Config);
        string path = dir.File("agent.json", "// c\n" + Agent.Replace("{name}", "solo"));
        var e = Assert.Throws<ConfigException>(() => AgentFile.Add(ConfigLoader.Load(new KitsunePaths(dir.Path)), path, out _));
        Assert.Contains("rename it to .jsonc", e.Message);
    }
}
