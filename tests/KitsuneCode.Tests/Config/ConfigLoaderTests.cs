using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

public class ConfigLoaderTests
{
    private const string ValidConfig = """
        {
          "defaults": { "agent": "build", "model": "llama/local", "compactAt": 0.85 },
          "shell": { "kind": "bash", "path": "C:\\Program Files\\Git\\bin\\bash.exe" },
          "retries": 3
        }
        """;

    private const string LlamaProvider = """
        {
          "connection": { "type": "openai", "baseUrl": "http://127.0.0.1:1/v1", "apiKey": "{env:KITSUNECODE_TEST_KEY}" },
          "models": {
            "local": { "id": "local", "contextWindow": 131072, "maxOutputTokens": 32768,
                       "preserveReasoning": "currentTurn", "thinkTags": false,
                       "reasoningLevels": ["low", "medium", "high"], "reasoningEffort": "low" }
          }
        }
        """;

    private const string AnthropicProvider = """
        {
          "connection": { "type": "anthropic", "apiKey": "{env:ANTHROPIC_API_KEY}" },
          "models": { "sonnet": { "id": "claude-sonnet-5-5", "reasoningLevels": { "low": 2048, "high": 16000 } } }
        }
        """;

    [Fact]
    public void Loads_the_reference_shapes()
    {
        using var dir = new TempDir();
        dir.File("config.json", ValidConfig);
        dir.File("providers/llama.json", LlamaProvider);
        dir.File("providers/anthropic.json", AnthropicProvider);
        dir.File("mcp.json", """
            { "servers": {
                "kitsune-lua": { "type": "stdio", "command": "C:\\k\\Kitsune.exe", "args": ["main.lua"], "env": {}, "timeoutMs": 300000 },
                "mgba": { "type": "http", "url": "http://127.0.0.1:8771/mcp", "timeoutMs": 300000 } } }
            """);
        dir.File("agents/build.json", """
            {
              "name": "build", "model": "llama/local", "reasoningEffort": "low", "systemPrompt": "hi",
              "contextFiles": ["AGENTS.md"],
              "tools": { "read": "allow", "edit": "ask", "bash": "ask", "mcp__kitsune-lua__*": "allow" },
              "externalPaths": "ask", "repeatLimit": 3,
              "limits": { "maxWallTime": "45m", "maxToolCalls": 500, "maxSteps": 200 },
              "output": { "maxLines": 2000, "maxBytes": 51200 },
              "compaction": { "at": 0.85, "keepTurns": 2 },
              "shell": { "kind": "powershell" },
              "envRemove": ["SOME_VAR"],
              "skills": ["%USERPROFILE%/.config/kitsunecode/skills"],
              "hooks": { "PostToolUse": [ { "match": "mcp__mgba__*", "command": "kitsune x.lua", "timeoutMs": 5000 } ] }
            }
            """);

        var config = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.Equal(ProviderType.OpenAI, config.App.Providers["llama"].Type);
        Assert.Equal("{env:KITSUNECODE_TEST_KEY}", config.App.Providers["llama"].ApiKey!.Reference);
        Assert.Equal(PreserveReasoning.CurrentTurn, config.Model("llama/local").PreserveReasoning);
        Assert.Equal(["low", "medium", "high"], config.Model("llama/local").ReasoningLevels!.Names);
        Assert.Equal(16000, config.Model("anthropic/sonnet").ReasoningLevels!.Budgets!["high"]);
        Assert.Equal(ShellKind.Bash, config.App.Shell!.Kind);
        Assert.Equal(McpTransport.Http, config.Mcp.Servers["mgba"].Type);

        var agent = config.Agent("build");
        Assert.Equal(Permission.Allow, agent.Tools["read"]);
        Assert.Equal(Permission.Ask, agent.Tools["bash"]);
        Assert.Equal(TimeSpan.FromMinutes(45), agent.Limits.MaxWallTime);
        Assert.Equal(ShellKind.PowerShell, agent.Shell!.Kind);
        Assert.Equal(5000, agent.Hooks["PostToolUse"][0].TimeoutMs);
    }

    [Theory]
    [InlineData("""{ "defaults": { "model": "ghost" } }""", "defaults.model")]
    [InlineData("""{ "retriez": 3 }""", "retriez")]
    public void Config_errors_name_the_file_and_field(string json, string field)
    {
        using var dir = new TempDir();
        string file = dir.File("config.json", json);
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Equal(file, error.File);
        Assert.Contains(field, error.Message);
        Assert.StartsWith(file, error.Message);
    }

    [Theory]
    [InlineData("""{ "connection": { "type": "openai" } }""", "connection.baseUrl")]
    [InlineData("""{ "connection": { "type": "gopher", "baseUrl": "x" } }""", "connection.type")]
    [InlineData("""{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x", "contextWindow": "big" } } }""", "models.m.contextWindow")]
    [InlineData("""{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x", "contextWindow": 0 } } }""", "models.m.contextWindow")]
    [InlineData("""{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x", "maxOutputTokens": -1 } } }""", "models.m.maxOutputTokens")]
    [InlineData("""{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x", "compactAt": 1.5 } } }""", "models.m.compactAt")]
    [InlineData("""{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "" } } }""", "models.m.id")]
    [InlineData("""{ "connection": { "type": "anthropic", "cacheLifetime": "2h" } }""", "connection.cacheLifetime")]
    [InlineData("""{ "connection": { "type": "openai", "baseUrl": "http://x/v1", "cacheLifetime": "1h" } }""", "connection.cacheLifetime")]
    public void Provider_file_errors_name_the_file_and_field(string json, string field)
    {
        using var dir = new TempDir();
        string file = dir.File("providers/p.json", json);
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Equal(file, error.File);
        Assert.Contains(field, error.Message);
    }

    [Fact]
    public void A_provider_file_takes_cacheLifetime_and_has_none_when_it_is_not_written()
    {
        using var dir = new TempDir();
        dir.File("providers/hour.json", """{ "connection": { "type": "anthropic", "cacheLifetime": "1h" } }""");
        dir.File("providers/short.json", """{ "connection": { "type": "anthropic", "cacheLifetime": "5m" } }""");
        dir.File("providers/plain.json", """{ "connection": { "type": "anthropic" } }""");
        var app = ConfigLoader.Load(new KitsunePaths(dir.Path)).App;

        Assert.Equal(CacheLifetime.OneHour, app.Providers["hour"].CacheLifetime);
        Assert.Equal(CacheLifetime.FiveMinutes, app.Providers["short"].CacheLifetime);
        Assert.Null(app.Providers["plain"].CacheLifetime);
    }

    [Theory]
    [InlineData("""{ "description": "no name" }""", "name")]
    [InlineData("""{ "name": "a", "limits": { "maxWallTime": "soon" } }""", "limits.maxWallTime")]
    [InlineData("""{ "name": "a", "tools": { "read": "maybe" } }""", "tools.read")]
    [InlineData("""{ "name": "a", "hooks": { "OnTuesday": [] } }""", "hooks.OnTuesday")]
    [InlineData("""{ "name": "a", "compaction": { "prompt": "x", "promptFile": "y.md" } }""", "compaction.promptFile")]
    [InlineData("""{ "name": "a", "limits": { "maxSteps": 0 } }""", "limits.maxSteps")]
    [InlineData("""{ "name": "a", "limits": { "maxToolCalls": -2 } }""", "limits.maxToolCalls")]
    [InlineData("""{ "name": "a", "limits": { "maxWallTime": "0m" } }""", "limits.maxWallTime")]
    public void Agent_errors_name_the_file_and_field(string json, string field)
    {
        using var dir = new TempDir();
        string file = dir.File("agents/a.json", json);
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Equal(file, error.File);
        Assert.Contains(field, error.Message);
    }

    [Theory]
    [InlineData("config.json", """{ "defaults": null }""")]
    [InlineData("providers/p.json", """{ "connection": null }""")]
    [InlineData("providers/p.json", """{ "connection": { "type": "openai", "baseUrl": "http://x/v1" }, "models": { "x": null } }""")]
    [InlineData("mcp.json", """{ "servers": { "a": null } }""")]
    [InlineData("agents/a.json", """{ "name": "a", "tools": null }""")]
    [InlineData("agents/a.json", """{ "name": "a", "hooks": { "Stop": null } }""")]
    [InlineData("agents/a.json", """{ "name": "a", "hooks": { "Stop": [null] } }""")]
    [InlineData("agents/a.json", """{ "name": "a", "compaction": null }""")]
    [InlineData("agents/a.json", """{ "name": "a", "limits": null }""")]
    public void An_explicit_null_where_a_value_belongs_is_a_config_error_naming_the_file(string name, string json)
    {
        using var dir = new TempDir();
        string file = dir.File(name, json);

        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Equal(file, error.File);
    }

    [Theory]
    [InlineData("mcp__my.srv__*")]
    [InlineData("mcp__srv__fs/read")]
    [InlineData("mcp__srv__a b")]
    public void A_tools_key_for_an_mcp_tool_that_a_model_api_name_cannot_hold_is_refused_with_the_field(string key)
    {
        using var dir = new TempDir();
        dir.File("agents/a.json", $$"""{ "name": "a", "tools": { "{{key}}": "deny" } }""");

        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Contains("tools.", error.Message);
        Assert.Contains("MCP tool names", error.Message);
    }

    [Theory]
    [InlineData("mcp__my_srv__*")]
    [InlineData("mcp__*__get_?")]
    [InlineData("mcp__srv__list-files")]
    [InlineData("bash")]
    public void A_tools_key_that_can_match_an_mcp_tool_name_loads(string key)
    {
        using var dir = new TempDir();
        dir.File("agents/a.json", $$"""{ "name": "a", "tools": { "{{key}}": "deny" } }""");

        Assert.Contains("a", ConfigLoader.Load(new KitsunePaths(dir.Path)).Agents.Keys);
    }

    [Theory]
    [InlineData("allow", Permission.Allow)]
    [InlineData("ask", Permission.Ask)]
    [InlineData("deny", Permission.Deny)]
    public void Each_of_the_three_values_loads_for_tools_and_child_permissions(string value, Permission expected)
    {
        using var dir = new TempDir();
        dir.File("agents/a.json", $$"""{ "name": "a", "tools": { "bash": "{{value}}" }, "childPermissions": { "bash": "{{value}}", "elicitation": "{{value}}" } }""");

        var agent = ConfigLoader.Load(new KitsunePaths(dir.Path)).Agent("a");

        Assert.Equal(expected, agent.Tools["bash"]);
        Assert.Equal((expected, expected), (agent.ChildPermissions["bash"], agent.ChildPermissions["elicitation"]));
    }

    [Theory]
    [InlineData("""{ "name": "a", "tools": { "bash": { "default": "ask", "deny": ["rm *"] } } }""", "tools.bash")]
    [InlineData("""{ "name": "a", "tools": { "read": "allow", "bash": { "default": "allow" } } }""", "tools.bash")]
    [InlineData("""{ "name": "a", "childPermissions": { "bash": { "default": "ask", "allow": ["git *"] } } }""", "childPermissions.bash")]
    public void The_object_form_with_command_patterns_fails_to_load_naming_the_file_and_key(string json, string key)
    {
        using var dir = new TempDir();
        string file = dir.File("agents/a.json", json);

        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Equal(file, error.File);
        Assert.Equal($"{file}: {key}: command patterns are no longer supported; use \"allow\", \"ask\" or \"deny\" (line 1)", error.Message);
    }

    [Fact]
    public void Off_loads_on_a_server_wildcard()
    {
        using var dir = new TempDir();
        dir.File("agents/a.json", """{ "name": "a", "tools": { "mcp__files__*": "off", "mcp__files__read": "allow" } }""");

        Assert.Equal(Permission.Off, ConfigLoader.Load(new KitsunePaths(dir.Path)).Agent("a").Tools["mcp__files__*"]);
    }

    [Theory]
    [InlineData("""{ "name": "a", "tools": { "bash": "off" } }""", "tools.bash")]
    [InlineData("""{ "name": "a", "tools": { "mcp__files__read": "off" } }""", "tools.mcp__files__read")]
    [InlineData("""{ "name": "a", "tools": { "mcp__*": "off" } }""", "tools.mcp__*")]
    [InlineData("""{ "name": "a", "tools": { "mcp__files__read_*": "off" } }""", "tools.mcp__files__read_*")]
    [InlineData("""{ "name": "a", "tools": { "mcp__*__*": "off" } }""", "tools.mcp__*__*")]
    [InlineData("""{ "name": "a", "childPermissions": { "mcp__files__*": "off" } }""", "childPermissions.mcp__files__*")]
    [InlineData("""{ "name": "a", "externalPaths": "off" }""", "externalPaths")]
    public void Off_anywhere_but_a_server_wildcard_fails_to_load_naming_the_file_and_key(string json, string key)
    {
        using var dir = new TempDir();
        string file = dir.File("agents/a.json", json);

        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Equal(file, error.File);
        Assert.Equal($"{file}: {key}: \"off\" is only for a whole MCP server, on a key such as \"mcp__<server>__*\"; use \"allow\", \"ask\" or \"deny\"", error.Message);
    }

    [Fact]
    public void Another_word_is_not_a_permission()
    {
        using var dir = new TempDir();
        dir.File("agents/a.json", """{ "name": "a", "tools": { "bash": "sometimes" } }""");

        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Contains("tools.bash", error.Message);
        Assert.Contains("must be \"allow\", \"ask\" or \"deny\"", error.Message);
    }

    [Fact]
    public void Mcp_errors_name_the_file_and_field()
    {
        using var dir = new TempDir();
        string file = dir.File("mcp.json", """{ "servers": { "s": { "type": "http" } } }""");
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Equal(file, error.File);
        Assert.Contains("servers.s.url", error.Message);
    }

    [Theory]
    [InlineData("45m", 45 * 60)]
    [InlineData("90s", 90)]
    [InlineData("1h30m", 90 * 60)]
    public void Durations_parse(string text, int seconds)
    {
        Assert.True(Duration.TryParse(text, out var value));
        Assert.Equal(TimeSpan.FromSeconds(seconds), value);
    }

    [Theory]
    [InlineData("0m")]
    [InlineData("0h0s")]
    [InlineData("99999999999h")]
    [InlineData("100001s")]
    public void Zero_and_overflowing_durations_are_refused(string text) => Assert.False(Duration.TryParse(text, out _));

    [Fact]
    public void An_MCP_server_timeout_that_is_not_above_zero_is_a_config_error()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", """{ "servers": { "x": { "type": "stdio", "command": "x", "timeoutMs": 0 } } }""");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Contains("servers.x.timeoutMs", e.Message);
    }
}
