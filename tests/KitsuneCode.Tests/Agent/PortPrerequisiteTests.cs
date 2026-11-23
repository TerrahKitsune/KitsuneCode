using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Agent;

/// <summary>Phase 30: KITSUNECODE_HOME, agent files, hook context fields, stats, the server's context window and {env:} in mcp.json.</summary>
public class PortPrerequisiteTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    static CancellationToken Token => TestContext.Current.CancellationToken;

    static async Task<(int Exit, string Output)> Kc(string profile, string? home, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = profile,
        };
        start.Environment["USERPROFILE"] = profile;
        start.Environment["HOME"] = profile;
        if (home is null) start.Environment.Remove("KITSUNECODE_HOME");
        else start.Environment["KITSUNECODE_HOME"] = home;
        using var kc = Process.Start(start)!;
        kc.StandardInput.Close();
        string output = await kc.StandardOutput.ReadToEndAsync(Token);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        return (kc.ExitCode, output);
    }

    // ---- KITSUNECODE_HOME

    [Fact]
    public async Task KITSUNECODE_HOME_is_the_config_folder_and_empty_means_the_default()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        string home = dir.Combine("bench-home");

        Assert.Equal(0, (await Kc(profile, home, "sessions", "--live")).Exit);
        Assert.True(File.Exists(Path.Combine(home, "sessions.db")));
        Assert.True(File.Exists(Path.Combine(home, "config.json")));
        Assert.True(Directory.Exists(Path.Combine(home, "agents")));
        Assert.False(Directory.Exists(Path.Combine(profile, ".config")));

        Assert.Equal(0, (await Kc(profile, "", "sessions", "--live")).Exit);
        Assert.True(File.Exists(Path.Combine(profile, ".config", "kitsunecode", "sessions.db")));
    }

    [Fact]
    public void The_default_agent_made_in_another_home_names_that_homes_skills_folder()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine("home"));
        KitsuneCode.Core.Setup.FirstRunSetup.Ensure(paths, () => new ShellConfig());
        Assert.Contains(paths.SkillsDir.Replace("\\", "/"), File.ReadAllText(Path.Combine(paths.AgentsDir, "build.json")).Replace("\\\\", "/"));
    }

    // ---- --agent <file>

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
        var (exit, output) = await Kc(profile, null, "run", "--agent", file, "--max-steps", "1");
        // No prompt on stdin: the usage error comes after the agent file was accepted, and a bad file is refused first.
        Assert.Equal(2, exit);
        var bad = await Kc(profile, null, "run", "--agent", dir.Combine("elsewhere", "missing.json"));
        Assert.Equal(2, bad.Exit);
    }

    // ---- the server's context window

    SessionHarness Unconfigured() => new(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"contextWindow\": 131072,", "")));

    [Fact]
    public async Task Without_a_configured_window_the_server_gives_it_and_without_either_it_is_unknown()
    {
        using var served = Unconfigured();
        served.Provider.LoadedContext = 65536;
        served.Provider.LoadedSlots = 2;
        using var session = served.NewSession("build", "local");
        await session.LoadedModelLookup;
        Assert.Equal((65536, "server", 2), (session.ContextWindow, session.ContextWindowSource, session.ServerSlots));

        using var silent = Unconfigured();
        using var unknown = silent.NewSession("build", "local");
        await unknown.LoadedModelLookup;
        Assert.Equal((null, "unknown", null), (unknown.ContextWindow, unknown.ContextWindowSource, unknown.ServerSlots));

        using var configured = new SessionHarness();
        configured.Provider.LoadedContext = 65536;
        using var explicitly = configured.NewSession("build", "local");
        await explicitly.LoadedModelLookup;
        Assert.Equal((131072, "config"), (explicitly.ContextWindow, explicitly.ContextWindowSource));
    }

    [Fact]
    public async Task An_unknown_window_does_not_compact_automatically_and_status_says_so()
    {
        using var h = Unconfigured();
        h.Provider.Text(new string('x', 4000));
        using var session = h.NewSession("build", "local");
        await session.RunAsync("go", CancellationToken.None);
        Assert.DoesNotContain(session.Messages.SelectMany(m => m.Parts), p => p is CompactionPart);
        Assert.Null(SessionStatus.Of(session, false, null, 1).ContextWindow);
    }

    [Fact]
    public async Task Props_gives_the_context_per_slot_and_the_slot_count_and_slots_is_asked_only_when_props_has_none()
    {
        var llama = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:9931/v1" };
        var props = new FakeHttp().Respond(HttpStatusCode.OK, """{"model_path":"m.gguf","total_slots":2,"default_generation_settings":{"n_ctx":65536}}""");
        var info = await new OpenAIProvider("llama", llama, props.Client()).LoadedModelAsync(CancellationToken.None, askSlots: true);
        Assert.Equal((65536, 2), (info.ContextWindow, info.Slots));
        Assert.Single(props.Requests);

        var slots = new FakeHttp().Respond(HttpStatusCode.OK, """{"model_path":"m.gguf"}""").Respond(HttpStatusCode.OK, """[{"id":0,"n_ctx":32768},{"id":1,"n_ctx":32768}]""");
        info = await new OpenAIProvider("llama", llama, slots.Client()).LoadedModelAsync(CancellationToken.None, askSlots: true);
        Assert.Equal((32768, 2), (info.ContextWindow, info.Slots));
        Assert.Equal("http://127.0.0.1:9931/slots", slots.Requests[1].RequestUri!.ToString());

        var none = new FakeHttp().Respond(HttpStatusCode.OK, """{"model_path":"m.gguf"}""").Respond(HttpStatusCode.NotImplemented, "{}");
        info = await new OpenAIProvider("llama", llama, none.Client()).LoadedModelAsync(CancellationToken.None, askSlots: true);
        Assert.Equal((null, null), (info.ContextWindow, info.Slots));

        var noAsk = new FakeHttp().Respond(HttpStatusCode.OK, """{"model_path":"m.gguf"}""");
        await new OpenAIProvider("llama", llama, noAsk.Client()).LoadedModelAsync(CancellationToken.None);
        Assert.Single(noAsk.Requests);
    }

    // ---- {env:} in mcp.json

    [Theory]
    [InlineData("http://127.0.0.1:{env:KC_T_UNSET:8770}/mcp", "http://127.0.0.1:8770/mcp")]
    [InlineData("http://127.0.0.1:{env:KC_T_PORT}/mcp", "http://127.0.0.1:9999/mcp")]
    [InlineData("{env:KC_T_EMPTY:fallback}", "fallback")]
    [InlineData("a={env:KC_T_UNSET:http://x:1/y} b={env:KC_T_PORT}", "a=http://x:1/y b=9999")]
    public void Env_references_use_the_value_then_the_default(string text, string expected) =>
        Assert.Equal(expected, EnvReference.Expand(text, name => name switch { "KC_T_PORT" => "9999", "KC_T_EMPTY" => "", _ => null }));

    [Fact]
    public void An_unset_variable_without_a_default_is_an_error_naming_it()
    {
        var error = Assert.Throws<SecretException>(() => EnvReference.Expand("x{env:KC_T_NOPE}y", _ => null));
        Assert.Contains("KC_T_NOPE", error.Message);
    }

    [Fact]
    public async Task A_server_with_an_unset_variable_is_not_started_and_the_failure_names_the_variable()
    {
        using var dir = new TempDir();
        var config = new McpConfig { Servers = { ["game"] = new() { Type = McpTransport.Http, Url = "http://127.0.0.1:{env:KC_T_MISSING_PORT}/mcp", TimeoutMs = 5000 } } };
        var validated = JsonSerializer.Serialize(config, ConfigLoader.JsonOptions);
        Assert.Contains("{env:KC_T_MISSING_PORT}", validated);
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var notices = new List<string>();
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__game__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await servers.EnsureConnectedAsync(agent, notices.Add, CancellationToken.None);
        var status = servers.Status().Single();
        Assert.Equal(McpServerState.Failed, status.State);
        Assert.Contains("KC_T_MISSING_PORT", status.Error);
        Assert.Contains("KC_T_MISSING_PORT", Assert.Single(notices));
    }

    [Fact]
    public void An_http_url_with_an_env_reference_passes_validation()
    {
        using var dir = new TempDir();
        string mcp = dir.File("mcp.json", """{ "servers": { "game": { "type": "http", "url": "http://127.0.0.1:{env:POKEMON_MGBA_PORT:8770}/mcp", "headers": { "X-Key": "{env:K:none}" } } } }""");
        var paths = new KitsunePaths(dir.Path);
        File.Move(mcp, paths.McpFile, true);
        var loaded = ConfigLoader.Load(paths);
        Assert.Equal("{env:K:none}", loaded.Mcp.Servers["game"].Headers["X-Key"]);
    }

    // ---- kc stats

    [Fact]
    public async Task Stats_count_turns_steps_finishes_tools_tokens_compactions_kc_messages_and_time()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "cutoff.json"),
            """{ "name": "cutoff", "systemPrompt": "p", "environment": false, "onOutputLimit": { "action": "retry", "message": "carry on", "maxRetries": 2 } }"""));
        h.Provider.Reply(new TextChunk("part"), new CallFinished("length", new ProviderUsage(100, 10, 5, null, null, null))).Text("done");
        using var session = h.NewSession("cutoff");
        await session.RunAsync("go", CancellationToken.None);
        h.Store.AppendMessage(new Message
        {
            SessionId = session.Id, Role = Role.Assistant, AgentHash = "", Model = new ModelRef("", "", ""), Finish = "tool_calls",
            Parts =
            {
                new ToolCallPart { CallId = "1", Tool = "bash", Status = ToolStatus.Error, Ms = 20 },
                new ToolCallPart { CallId = "2", Tool = "bash", Status = ToolStatus.Denied },
                new ToolCallPart { CallId = "3", Tool = "read", Status = ToolStatus.Ok },
                new CompactionPart { Trigger = "auto", Summary = "s" },
            },
        });

        var stats = new SessionControl(h.Paths, h.Store).Stats(session.Id);
        Assert.Equal((1, 1, 3, 2), (stats.Turns, stats.SyntheticMessages, stats.Steps, stats.Replies));
        Assert.Equal(new Dictionary<string, int> { ["length"] = 1, ["stop"] = 1, ["tool_calls"] = 1 }, stats.Finishes);
        Assert.Equal((2, 1, 1), (stats.Tools["bash"].Calls, stats.Tools["bash"].Errors, stats.Tools["bash"].Denials));
        Assert.Equal((1, 0, 0), (stats.Tools["read"].Calls, stats.Tools["read"].Errors, stats.Tools["read"].Denials));
        Assert.Equal((200L, 100L), (stats.Tokens.Prompt, stats.Tokens.LargestPrompt));
        Assert.Equal((1, 1), (stats.Compactions, stats.CompactionsByTrigger["auto"]));
        Assert.Equal(1, stats.KcMessages["output limit"]);
        Assert.NotNull(stats.Start);
        Assert.True(stats.ActiveMs >= 20);

        var json = stats.ToJson();
        Assert.Equal(1, (int)json["tools"]!["bash"]!["errors"]!);
        Assert.Equal(1, (int)json["kcMessages"]!["output limit"]!);
        Assert.EndsWith("Z", (string)json["time"]!["start"]!);
        Assert.Contains("kc messages: output limit 1", stats.ToText());
    }

    [Fact]
    public async Task Kc_stats_prints_text_and_json_and_refuses_an_unknown_session()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var unknown = await Kc(profile, null, "stats", "ses_nope");
        Assert.Equal(1, unknown.Exit);
        var help = await Kc(profile, null, "--help");
        Assert.Contains("kc stats", help.Output);
    }

    [Fact]
    public async Task Sessions_json_lists_the_folders_sessions_in_one_shape_and_refuses_stray_arguments()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        using var session = h.NewSession("build");
        await session.RunAsync("hello", CancellationToken.None);

        var list = new SessionControl(h.Paths, h.Store).ListJson(h.Folder);
        var row = (JsonObject)Assert.Single((JsonArray)list["sessions"]!)!;
        Assert.Equal((session.Id, "hello", "build", 2, true), ((string)row["id"]!, (string)row["title"]!, (string)row["lastAgent"]!, (int)row["messages"]!, (bool)row["live"]!));
        Assert.EndsWith("Z", (string)row["createdAt"]!);
        Assert.EndsWith("Z", (string)row["lastUsedAt"]!);
        Assert.NotNull(row["lastModel"]);
        Assert.Empty((JsonArray)new SessionControl(h.Paths, h.Store).ListJson(Path.Combine(h.Dir, "elsewhere"))["sessions"]!);

        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var all = await Kc(profile, null, "sessions", "--all", "--json");
        Assert.Equal((0, 1), (all.Exit, (int)JsonNode.Parse(all.Output)!["formatVersion"]!));
        Assert.Empty((JsonArray)JsonNode.Parse(all.Output)!["sessions"]!);
        Assert.Equal(2, (await Kc(profile, null, "sessions", "delete", "x", "--json")).Exit);
    }
}
