using System.Net;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Config;

/// <summary>A model that is gone or disabled falls back to the default; the model list; the CLI.</summary>
public class ProviderUseTests
{
    private const string Key = "sk-list-KEY-555";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void An_agents_model_that_is_disabled_or_gone_gives_the_default_model_with_a_notice()
    {
        using var h = new SessionHarness(paths =>
        {
            AddOther(paths);
            File.WriteAllText(Path.Combine(paths.AgentsDir, "picky.json"), """{ "name": "picky", "model": "llama/other" }""");
            File.WriteAllText(Path.Combine(paths.AgentsDir, "lost.json"), """{ "name": "lost", "model": "llama/nowhere" }""");
        });
        new ProviderStore(h.Paths).SetDisabled("llama/other", true);

        using var disabled = h.NewSession("picky");
        Assert.Equal("llama/local", disabled.Model.Name);
        Assert.Contains("using the default model 'llama/local'", Fallback(h.Sink, "llama/other"));
        using var gone = h.NewSession("lost");
        Assert.Equal("llama/local", gone.Model.Name);
        Assert.Contains("using the default model 'llama/local'", Fallback(h.Sink, "llama/nowhere"));
    }

    [Fact]
    public void The_model_option_names_a_disabled_model_and_the_default_takes_its_place_with_a_notice()
    {
        using var h = new SessionHarness(AddOther);
        new ProviderStore(h.Paths).SetDisabled("llama/other", true);

        using var session = h.NewSession(model: "llama/other");

        Assert.Equal("llama/local", session.Model.Name);
        Assert.Contains("'llama/other'", Fallback(h.Sink, "llama/other"));
    }

    [Fact]
    public async Task A_resumed_session_whose_model_was_disabled_since_continues_on_the_default_model_with_a_notice()
    {
        using var h = new SessionHarness(AddOther);
        h.Provider.Text("hi");
        string id;
        using (var first = h.NewSession(model: "llama/other"))
        {
            Assert.Equal("llama/other", first.Model.Name);
            await first.RunAsync("hello", Token);
            id = first.Id;
        }
        new ProviderStore(h.Paths).SetDisabled("llama/other", true);

        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);

        Assert.Equal("llama/local", resumed.Model.Name);
        Assert.Contains("'llama/other'", Fallback(h.Sink, "llama/other"));
    }

    [Fact]
    public async Task A_session_stored_with_a_full_name_resumes_and_one_stored_with_a_bare_key_is_refused_naming_the_full_name()
    {
        using var h = new SessionHarness(AddOther);
        h.Provider.Text("hi");
        string id;
        using (var first = h.NewSession(model: "llama/other"))
        {
            await first.RunAsync("hello", Token);
            id = first.Id;
        }
        Assert.Equal("llama/other", h.Store.GetSession(id)!.LastModel);
        using (var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null))
        {
            Assert.Equal("llama/other", resumed.Model.Name);
        }

        var info = h.Store.GetSession(id)!;
        info.LastModel = "other"; // as an older version stored it
        h.Store.UpdateSession(info);
        var refused = Assert.Throws<SessionException>(() => AgentSession.Resume(h.Services(), h.Sink, id, null, null));
        Assert.Contains("No model named 'other'", refused.Message);
        Assert.Contains("use llama/other", refused.Message);
        using var given = AgentSession.Resume(h.Services(), h.Sink, id, null, "llama/local"); // --model overrides what is stored
        Assert.Equal("llama/local", given.Model.Name);
    }

    [Fact]
    public void An_agent_whose_model_is_a_bare_key_is_refused_naming_the_full_name_and_one_whose_provider_is_gone_still_falls_back()
    {
        using var h = new SessionHarness(paths =>
        {
            AddOther(paths);
            File.WriteAllText(Path.Combine(paths.AgentsDir, "bare.json"), """{ "name": "bare", "model": "other" }""");
            File.WriteAllText(Path.Combine(paths.AgentsDir, "gone.json"), """{ "name": "gone", "model": "oldprovider/other" }""");
        });

        var refused = Assert.Throws<SessionException>(() => h.NewSession("bare"));
        Assert.Contains("use llama/other", refused.Message);
        using var session = h.NewSession("gone");
        Assert.Equal("llama/local", session.Model.Name);
        Assert.Contains("'oldprovider/other'", Fallback(h.Sink, "oldprovider/other"));
    }

    [Fact]
    public void Switching_to_a_disabled_model_is_refused_and_an_enabled_one_works()
    {
        using var h = new SessionHarness(AddOther);
        using var session = h.NewSession();
        session.SwitchModel("llama/other");
        Assert.Equal("llama/other", session.Model.Name);

        new ProviderStore(h.Paths).SetDisabled("llama/other", true);
        var stale = h.Services();
        using var again = AgentSession.Create(stale, h.Sink, h.Folder, null, null);
        var e = Assert.Throws<SessionException>(() => again.SwitchModel("llama/other"));
        Assert.Contains("not available", e.Message);
        Assert.Equal("llama/local", again.Model.Name);
    }

    [Fact]
    public void A_session_with_no_model_at_all_says_how_to_add_one()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        Core.Setup.FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });
        var services = new SessionServices { Config = ConfigLoader.Load(paths), Store = new Storage_(paths).Store, Providers = new ScriptedProvider(), Tools = (_, _) => new KitsuneCode.Core.Tools.ToolBox([]) };
        var e = Assert.Throws<SessionException>(() => AgentSession.Create(services, new RecordingSink(), dir.Path, null, null));
        Assert.Contains("/providers", e.Message);
        services.Store.Dispose();
    }

    [Fact]
    public async Task An_openai_list_is_asked_with_a_bearer_key_and_gives_the_ids_in_order()
    {
        using var dir = new TempDir();
        var server = new FakeServer(_ => Json("""{ "data": [ { "id": "zeta" }, { "id": "alpha", "object": "model" } ] }"""));
        var provider = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "https://cloud/v1/", ApiKey = SecretRef.Parse("{file:" + dir.File("k.txt", Key) + "}") };

        var list = await ModelLister.ListAsync(new HttpClient(server), provider, Token);

        Assert.Equal(["alpha", "zeta"], list.Ids);
        Assert.Null(list.Problem);
        var request = Assert.Single(server.Requests);
        Assert.Equal("https://cloud/v1/models", request.RequestUri!.ToString());
        Assert.Equal($"Bearer {Key}", request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task A_list_that_says_more_than_the_id_gives_the_context_the_output_limit_and_whether_the_model_takes_images()
    {
        var server = new FakeServer(_ => Json("""
            { "data": [
              { "id": "full", "context_window": 1048576, "max_output_tokens": 393216, "input_modalities": ["text", "image"],
                "effort": { "supported_levels": ["low", "high", "max"], "default_level": "high" } },
              { "id": "text-only", "context_window": 64000, "input_modalities": ["text"] },
              { "id": "anthropic-style", "max_input_tokens": 1000000, "max_tokens": 128000 },
              { "id": "bare" },
              { "id": "odd", "context_window": "big", "max_output_tokens": 0 }
            ] }
            """));
        var provider = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "https://cloud/v1" };

        var list = await ModelLister.ListAsync(new HttpClient(server), provider, Token);

        var full = list.Details!["full"];
        Assert.Equal((1048576, 393216, true, "high"), (full.ContextWindow, full.MaxOutputTokens, full.Vision, full.DefaultLevel));
        Assert.Equal(["low", "high", "max"], full.ReasoningLevels);
        Assert.Equal(new ListedModel(64000, null, false), list.Details["text-only"]);
        Assert.Equal(new ListedModel(1000000, 128000, null), list.Details["anthropic-style"]);
        Assert.Equal(new ListedModel(null, null, null), list.Details["bare"]);
        Assert.Equal(new ListedModel(null, null, null), list.Details["odd"]);
    }

    [Fact]
    public async Task An_anthropic_list_is_asked_with_x_api_key_and_the_version_header()
    {
        var server = new FakeServer(_ => Json("""{ "data": [ { "id": "claude-sonnet-5-5", "type": "model" } ], "has_more": false }"""));
        string name = "KC_TEST_LIST_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(name, Key);
        try
        {
            var provider = new ProviderConfig { Type = ProviderType.Anthropic, ApiKey = SecretRef.Parse("{env:" + name + "}") };
            var list = await ModelLister.ListAsync(new HttpClient(server), provider, Token);

            Assert.Equal(["claude-sonnet-5-5"], list.Ids);
            var request = Assert.Single(server.Requests);
            Assert.StartsWith("https://api.anthropic.com/v1/models", request.RequestUri!.ToString());
            Assert.Equal(Key, request.Headers.GetValues("x-api-key").Single());
            Assert.Equal(KitsuneCode.Core.Providers.AnthropicProvider.ApiVersion, request.Headers.GetValues("anthropic-version").Single());
            Assert.Null(request.Headers.Authorization);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Theory]
    [InlineData(ProviderType.Anthropic, "https://api.anthropic.com", "https://api.anthropic.com/v1")]
    [InlineData(ProviderType.Anthropic, "https://api.anthropic.com/", "https://api.anthropic.com/v1")]
    [InlineData(ProviderType.Anthropic, "https://api.anthropic.com/v1", "https://api.anthropic.com/v1")]
    [InlineData(ProviderType.Anthropic, "https://other.example/apps/anthropic", "https://other.example/apps/anthropic")]
    [InlineData(ProviderType.OpenAI, "https://api.deepseek.com", "https://api.deepseek.com")]
    public async Task An_anthropic_address_that_is_only_a_host_gets_v1_and_any_other_address_is_used_as_written(ProviderType type, string written, string called)
    {
        var provider = new ProviderConfig { Type = type, BaseUrl = written };
        Assert.Equal(called, provider.Address!.TrimEnd('/'));

        var server = new FakeServer(_ => Json("""{ "data": [] }"""));
        await ModelLister.ListAsync(new HttpClient(server), provider, Token);
        Assert.StartsWith(called + "/models", Assert.Single(server.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task A_provider_without_a_list_gives_a_reason_without_the_key_so_the_menu_can_offer_add_by_id()
    {
        using var dir = new TempDir();
        var provider = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "https://cloud/v1", ApiKey = SecretRef.Parse("{file:" + dir.File("k.txt", Key) + "}") };

        var notFound = await ModelLister.ListAsync(new HttpClient(new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.NotFound))), provider, Token);
        Assert.Null(notFound.Ids);
        Assert.Equal("HTTP 404 at https://cloud/v1/models; the address may be wrong", notFound.Problem);

        var noData = await ModelLister.ListAsync(new HttpClient(new FakeServer(_ => Json("""{ "oops": 1 }"""))), provider, Token);
        Assert.Null(noData.Ids);

        var missingKey = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "https://cloud/v1", ApiKey = SecretRef.Parse("{file:" + dir.Combine("nope.txt") + "}") };
        var noKey = await ModelLister.ListAsync(new HttpClient(new FakeServer(_ => Json("{}"))), missingKey, Token);
        Assert.Null(noKey.Ids);
        Assert.DoesNotContain(Key, noKey.Problem);
    }

    [Fact]
    public async Task Kc_providers_json_lists_providers_models_enabled_default_and_the_file()
    {
        using var dir = new TempDir();
        string home = Prepare(dir, withOther: true);
        new ProviderStore(new KitsunePaths(home)).SetDisabled("llama/other", true);
        File.WriteAllText(Path.Combine(home, "providers", "hand.jsonc"), "// by hand\n{ \"connection\": { \"type\": \"anthropic\" }, \"models\": { \"hm\": { \"id\": \"h\" } } }");

        var (exit, output, _) = await KcProcess.RunWithErrorsAsync(dir.Path, home, "providers", "--json");

        Assert.Equal(0, exit);
        var json = JsonNode.Parse(output)!;
        Assert.Equal(2, (int)json["formatVersion"]!);
        Assert.Equal("llama/local", (string?)json["providers"]!.AsArray().Single(p => (string?)p!["name"] == "llama")!["models"]!.AsArray().Single(m => (string?)m!["key"] == "local")!["name"]);
        Assert.Equal("llama/local", (string?)json["defaultModel"]);
        var providers = json["providers"]!.AsArray().ToDictionary(p => (string)p!["name"]!);
        Assert.False((bool)providers["llama"]!["readOnly"]!);
        Assert.True((bool)providers["hand"]!["readOnly"]!);
        Assert.EndsWith("hand.jsonc", (string)providers["hand"]!["file"]!);
        var models = providers["llama"]!["models"]!.AsArray().ToDictionary(m => (string)m!["name"]!);
        Assert.True((bool)models["llama/local"]!["enabled"]!);
        Assert.True((bool)models["llama/local"]!["default"]!);
        Assert.False((bool)models["llama/other"]!["enabled"]!);
        Assert.False((bool)models["llama/other"]!["default"]!);
        Assert.Equal("anthropic", (string?)providers["hand"]!["type"]);

        var (textExit, text, _) = await KcProcess.RunWithErrorsAsync(dir.Path, home, "providers");
        Assert.Equal(0, textExit);
        Assert.Contains("llama", text);
        Assert.Contains("hand.jsonc, read only", text);
        Assert.Contains("other", text);
        Assert.DoesNotContain("api-key", text);
    }

    [Fact]
    public async Task Kc_models_disable_and_enable_toggle_a_model_the_default_and_a_jsonc_file_are_refused()
    {
        using var dir = new TempDir();
        string home = Prepare(dir, withOther: true);
        File.WriteAllText(Path.Combine(home, "providers", "hand.jsonc"), "// by hand\n{ \"connection\": { \"type\": \"anthropic\" }, \"models\": { \"hm\": { \"id\": \"h\" } } }");

        var disabled = await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "disable", "llama/other");
        Assert.Equal(0, disabled.Exit);
        Assert.False(ConfigLoader.Load(new KitsunePaths(home)).App.IsAvailable("llama/other"));
        var enabled = await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "enable", "llama/other");
        Assert.Equal(0, enabled.Exit);
        Assert.True(ConfigLoader.Load(new KitsunePaths(home)).App.IsAvailable("llama/other"));

        var theDefault = await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "disable", "llama/local");
        Assert.Equal(1, theDefault.Exit);
        Assert.Contains("default model", theDefault.Error);
        var hand = await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "disable", "hand/hm");
        Assert.Equal(1, hand.Exit);
        Assert.Contains("hand.jsonc has comments: edit it by hand, or rename it to .json to manage it here", hand.Error);
        var unknown = await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "disable", "llama/ghost");
        Assert.Equal(1, unknown.Exit);
        Assert.Equal(2, (await KcProcess.RunWithErrorsAsync(dir.Path, home, "models", "toggle", "x")).Exit);
    }

    [Fact]
    public async Task A_headless_run_with_no_providers_stops_with_the_message_and_an_old_shape_config_is_refused_by_the_real_kc()
    {
        using var empty = new TempDir();
        var none = await KcProcess.RunWithErrorsAsync(empty.Path, empty.Combine("home"), "run", "--cli-interactive");
        Assert.Equal(2, none.Exit);
        Assert.Contains("no providers: run kc to add one, or add providers/<name>.json", none.Error);

        using var old = new TempDir();
        string home = old.Combine("home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.json"), """
            { "providers": { "llama": { "type": "openai", "baseUrl": "http://127.0.0.1:1/v1" } },
              "models": { "local": { "provider": "llama", "id": "local" } }, "defaults": { "model": "local" } }
            """);
        var listed = await KcProcess.RunWithErrorsAsync(old.Path, home, "providers");
        Assert.Equal(2, listed.Exit);
        Assert.Contains("providers and models now live in providers", listed.Error);
        Assert.False(Directory.Exists(Path.Combine(home, "providers")) && Directory.GetFiles(Path.Combine(home, "providers")).Length > 0);
        Assert.Empty(Directory.GetFiles(home, "*.bak*"));
    }

    private static void AddOther(KitsunePaths paths)
    {
        string llama = Path.Combine(paths.ProvidersDir, "llama.json");
        File.WriteAllText(llama, File.ReadAllText(llama).Replace("\"models\": {", "\"models\": { \"other\": { \"id\": \"other-id\", \"contextWindow\": 1000 },"));
    }

    private static string Fallback(RecordingSink sink, string model) =>
        sink.Of<Notice>().Select(n => n.Message).Single(m => m.StartsWith($"Model '{model}' is not available"));

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    // ---- the CLI
    private static string Prepare(TempDir dir, bool withOther = false)
    {
        string home = dir.Combine("home");
        var paths = new KitsunePaths(home);
        Core.Setup.FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });
        TestProviders.Bootstrap(paths);
        if (withOther)
        {
            new ProviderStore(paths).AddModel("llama", "other", new ModelEntry("o"));
        }

        return home;
    }

    private sealed class Storage_(KitsunePaths paths)
    {
        public KitsuneCode.Storage.Sqlite.SqliteSessionStore Store { get; } = new(paths.Database);
    }

    // ---- the model list
    private sealed class FakeServer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }
}
