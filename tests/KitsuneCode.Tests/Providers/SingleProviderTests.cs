using System.Net;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Core.Tools.Sessions;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Providers;

/// <summary>The <c>single</c> provider type: one server, and the one model it has loaded.</summary>
public class SingleProviderTests
{
    private const string Single = """{ "connection": { "type": "single", "baseUrl": "http://127.0.0.1:1/v1" } }""";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the file
    [Fact]
    public void A_single_provider_file_with_a_models_table_does_not_load()
    {
        using var h = new SessionHarness();
        SessionHarness.EditLlama(h.Paths, _ => """{ "connection": { "type": "single", "baseUrl": "http://x/v1" }, "models": {} }""");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(h.Paths));

        Assert.Contains("llama.json: models: a single provider takes no models", e.Message);
    }

    [Fact]
    public void A_single_provider_needs_a_base_url()
    {
        using var h = new SessionHarness();
        SessionHarness.EditLlama(h.Paths, _ => """{ "connection": { "type": "single" } }""");

        Assert.Contains("connection.baseUrl: is required for a single provider", Assert.Throws<ConfigException>(() => ConfigLoader.Load(h.Paths)).Message);
    }

    [Fact]
    public void Adding_a_single_provider_writes_its_connection_and_no_models()
    {
        using var h = new SessionHarness();

        new ProviderStore(h.Paths).AddProvider("srv", ProviderType.Single, "http://127.0.0.1:9931/v1", "{env:KC_T_NONE}", null);

        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(h.Paths.ProvidersDir, "srv.json")))!.AsObject();
        Assert.Equal("""{"connection":{"type":"single","baseUrl":"http://127.0.0.1:9931/v1","apiKey":"{env:KC_T_NONE}"}}""", file.ToJsonString());
        Assert.True(ConfigLoader.Load(h.Paths).App.IsAvailable("srv/whatever"));
        Assert.Throws<ProviderStoreException>(() => new ProviderStore(h.Paths).AddProvider("bare", ProviderType.Single, " ", null, null));
    }

    [Fact]
    public void Any_name_under_a_single_provider_stands_for_its_one_model_and_others_do_not()
    {
        using var h = Harness();
        var app = ConfigLoader.Load(h.Paths).App;

        Assert.True(app.IsAvailable("llama/local"));
        Assert.True(app.IsAvailable("llama/anything/at all"));
        Assert.False(app.IsAvailable("local"));
        Assert.False(app.IsAvailable("other/local"));
        Assert.Equal(["llama/(offline)"], app.AvailableModels);
        Assert.True(app.SameModel("llama/local", "llama/qwen3.8"));

        app.ServerModels["llama"] = SingleModel.From("llama", "qwen3.8", null);
        Assert.Equal(["llama/qwen3.8"], app.AvailableModels);
        Assert.Same(app.ServerModels["llama"], app.Find("llama/local"));
    }

    [Theory]
    [InlineData("qwen3.8", "qwen3.8")]
    [InlineData("C:\\AI\\models\\Qwen3-8B-Q4_K_M.gguf", "Qwen3-8B-Q4_K_M")]
    [InlineData("/models/sub/gemma.GGUF", "gemma")]
    public async Task The_model_is_named_after_the_first_id_the_server_lists_without_folder_or_gguf_ending(string listed, string name)
    {
        var http = new FakeHttp()
            .Respond(HttpStatusCode.OK, new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = listed }, new JsonObject { ["id"] = "second" }) }.ToJsonString())
            .Respond(HttpStatusCode.NotFound, string.Empty);

        var model = await ProbeAsync(http);

        Assert.Equal(name, model.Key);
        Assert.Equal(listed, model.Id);
        Assert.Equal("http://127.0.0.1:9931/v1/models", http.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task What_props_reports_describes_the_model()
    {
        var http = new FakeHttp()
            .Respond(HttpStatusCode.OK, """{"data":[{"id":"qwen3.8"}]}""")
            .Respond(HttpStatusCode.OK, """
                { "model_path": "C:/m/Qwen3.gguf", "modalities": { "vision": true }, "total_slots": 2,
                  "default_generation_settings": { "n_ctx": 65536, "params": { "n_predict": 8192, "reasoning_format": "none" } },
                  "chat_template_caps": { "reasoning_effort_levels": ["low", "high"] } }
                """);

        var model = await ProbeAsync(http);

        Assert.Equal("llama/qwen3.8", model.FullName);
        Assert.Equal("Qwen3", model.Name);
        Assert.Equal(65536, model.ContextWindow);
        Assert.True(model.Vision);
        Assert.Equal(["low", "high"], model.ReasoningLevels!.Names);
        Assert.False(model.NoOutputLimit);
        Assert.Equal(8192, model.MaxOutputTokens);
        Assert.True(model.ThinkTags);
        Assert.Null(model.ReasoningEffort);
        Assert.Null(model.CompactAt);
    }

    [Fact]
    public async Task An_unlimited_output_and_a_parsed_reasoning_format_send_no_limit_and_use_no_think_tags()
    {
        var http = new FakeHttp()
            .Respond(HttpStatusCode.OK, """{"data":[{"id":"m"}]}""")
            .Respond(HttpStatusCode.OK, """{ "default_generation_settings": { "n_ctx": 4096, "params": { "n_predict": -1, "reasoning_format": "deepseek" } } }""");

        var model = await ProbeAsync(http);

        Assert.True(model.NoOutputLimit);
        Assert.False(model.ThinkTags);
        Assert.Null(model.Vision);
        Assert.Null(model.ReasoningLevels);
    }

    [Fact]
    public async Task A_server_without_props_still_has_its_model_with_nothing_reported()
    {
        var model = await ProbeAsync(new FakeHttp().Respond(HttpStatusCode.OK, """{"data":[{"id":"gpt-x"}]}""").Respond(HttpStatusCode.NotFound, "no"));

        Assert.Equal("llama/gpt-x", model.FullName);
        Assert.Null(model.ContextWindow);
        Assert.True(model.NoOutputLimit);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_or_lists_no_model_or_refuses_is_offline()
    {
        Assert.Equal("llama/(offline)", (await ProbeAsync(new FakeHttp().Throw(new HttpRequestException("refused")))).FullName);
        Assert.True((await ProbeAsync(new FakeHttp().Respond(HttpStatusCode.OK, """{"data":[]}"""))).IsOffline);
        Assert.True((await ProbeAsync(new FakeHttp().Respond(HttpStatusCode.Unauthorized, "{}"))).IsOffline);
    }

    // ---- the session
    [Fact]
    public async Task A_stale_name_resolves_to_the_loaded_model_and_the_request_carries_what_the_server_reported()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.LoadedContext = 65536;
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.Text("hi");
        using var session = h.NewSession(model: "llama/local");

        await session.RunAsync("hello", Token);

        Assert.Equal("llama/qwen3.8", session.Model.Name);
        Assert.Equal("qwen3.8", session.Model.Id);
        var request = Assert.Single(h.Provider.Requests);
        Assert.Equal("llama/qwen3.8", request.Model.Name);
        Assert.True(request.Config.NoOutputLimit);
        Assert.Equal(65536, session.ContextWindow);
        Assert.Equal(["low", "high"], session.ReasoningLevelNames);
        Assert.Null(request.ReasoningEffort);
    }

    [Fact]
    public async Task A_turn_on_an_offline_single_model_fails_with_a_clear_message_and_sends_nothing()
    {
        using var h = Harness();
        using var session = h.NewSession();

        var result = await session.RunAsync("hello", Token);

        Assert.Equal("error", result.Finish);
        Assert.Empty(h.Provider.Requests);
        Assert.Equal("llama/(offline)", session.Model.Name);
        var error = Assert.Single(h.Sink.Of<RunError>());
        Assert.Contains("(http://127.0.0.1:1/v1) does not answer", error.Message);
        Assert.Contains("nothing was sent", error.Message);
    }

    [Fact]
    public async Task The_session_tools_list_the_loaded_name_of_a_single_model()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.LoadedContext = 65536;
        h.Provider.Text("hi");
        using var session = h.NewSession();
        await session.RunAsync("hello", Token);
        var config = ConfigLoader.Load(h.Paths);
        config.App.ServerModels["llama"] = session.ModelConfig;

        string lines = SessionTools.ModelLines(config, [session.Model.Name], _ => (null, null, null));

        Assert.Equal("- llama/qwen3.8: provider llama; context 65536; no effort levels\n", lines);
    }

    [Fact]
    public async Task A_model_loaded_between_turns_is_taken_told_once_and_stored_under_its_name()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.LoadedContext = 131072;
        h.Provider.LoadedVision = true;
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.Text("one").Text("two").Text("three");
        using var session = h.NewSession();
        await session.RunAsync("look", Token, images: [new ToolImage("p.png", "image/png", 1, 1, 1)]);
        session.SetReasoningEffort("high");
        Assert.Equal("high", session.EffectiveEffort);

        h.Provider.ListedModel = "gemma";
        h.Provider.LoadedContext = 65536;
        h.Provider.LoadedVision = false;
        h.Provider.LoadedLevels = ["low"];
        await session.RunAsync("again", Token);
        await session.RunAsync("and again", Token);

        var notice = Assert.Single(Notices(h), n => n.StartsWith("The server of llama"));
        Assert.Equal(
            "The server of llama now has llama/gemma loaded (was llama/qwen3.8). The conversation holds images and llama/gemma does not take them; they are sent as placeholders. " +
                "The reasoning level 'high' is not one llama/gemma offers (low); none is sent, so the server's default applies.",
            notice);
        Assert.Null(h.Provider.Requests[1].ReasoningEffort);
        Assert.Equal(["llama/qwen3.8", "llama/gemma", "llama/gemma"], h.Provider.Requests.Select(r => r.Model.Name));
        Assert.Equal(65536, session.ContextWindow);
        Assert.False(session.Vision);
        Assert.Equal(["low"], session.ReasoningLevelNames);
        Assert.Equal(["llama/qwen3.8", "llama/gemma", "llama/gemma"], h.Store.Usage(session.Id).Select(u => u.Model.Name));
        Assert.Equal(["llama/qwen3.8", "llama/gemma", "llama/gemma"], h.Store.Messages(session.Id).Where(m => m.Role == Role.Assistant).Select(m => m.Model.Name));
        Assert.Equal("llama/gemma", h.Store.GetSession(session.Id)!.LastModel);
        Assert.Null(h.Store.GetSession(session.Id)!.ReasoningEffort);
    }

    [Fact]
    public async Task A_new_model_with_a_smaller_window_than_the_conversation_is_told_so()
    {
        using var h = Harness();
        h.Provider.ListedModel = "big";
        h.Provider.LoadedContext = 131072;
        h.Provider.Text("one").Text("summary").Text("two").Text("three");
        using var session = h.NewSession();
        await session.RunAsync("hello", Token);

        h.Provider.ListedModel = "small";
        h.Provider.LoadedContext = 100;
        await session.RunAsync("again", Token);

        Assert.Contains("The server of llama now has llama/small loaded (was llama/big). The conversation (105 tokens) is larger than its context window (100).", Notices(h));
    }

    [Fact]
    public async Task A_server_that_goes_offline_fails_the_turn_and_one_that_comes_back_with_another_model_is_told()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.Text("one").Text("two");
        using var session = h.NewSession();
        await session.RunAsync("hello", Token);

        h.Provider.LookupFails = true;
        var offline = await session.RunAsync("anyone?", Token);
        Assert.Equal("error", offline.Finish);
        Assert.Equal("llama/(offline)", session.Model.Name);
        Assert.Single(h.Provider.Requests);
        Assert.Equal("llama/qwen3.8", h.Store.GetSession(session.Id)!.LastModel);

        h.Provider.LookupFails = false;
        h.Provider.ListedModel = "gemma";
        var back = await session.RunAsync("back?", Token);

        Assert.Equal("stop", back.Finish);
        Assert.Equal("llama/gemma", session.Model.Name);
        Assert.Contains("The server of llama now has llama/gemma loaded (was llama/qwen3.8).", Notices(h));
    }

    [Fact]
    public async Task A_goal_turn_that_failed_before_its_prompt_was_stored_runs_the_prompt_again_once_the_server_is_back()
    {
        using var h = Harness();
        h.ToolBoxFactory = (_, session) => new ToolBox(session.IsReview ? [new ReviewAnswerTool(session)] : []);
        h.DelayHook = (_, _) =>
        {
            h.Provider.LookupFails = false;
            h.Provider.ListedModel = "qwen3.8";
            return Task.CompletedTask;
        };
        h.Provider.LookupFails = true;
        h.Provider.Text("done").ToolCall("review_answer", """{"verdict":"complete","reason":"fine"}""");
        using var session = h.NewSession();
        session.SetGoal("X works");
        var controller = new SessionController(session);

        controller.Execute(new SendMessage("go"));
        var result = await controller.CurrentRun!;

        Assert.Equal("complete", result.Finish);
        Assert.Single(session.Messages, m => m.Role == Role.User && m.Text == "go");
        Assert.Contains(Notices(h), n => n.StartsWith("connection lost, retrying in 1 s", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_resumed_on_another_model_than_it_was_saved_with_says_so_and_a_new_one_does_not()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.Text("one").Text("two");
        string id;
        using (var first = h.NewSession(model: "llama/local"))
        {
            await first.RunAsync("hello", Token);
            id = first.Id;
        }
        Assert.Empty(Notices(h));

        h.Provider.ListedModel = "gemma";
        using var resumed = KitsuneCode.Core.Agent.AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        await resumed.RunAsync("again", Token);

        Assert.Equal(["The server of llama now has llama/gemma loaded (was llama/qwen3.8)."], Notices(h));
    }

    [Fact]
    public async Task Switching_to_a_single_model_by_a_name_its_server_has_not_reported_is_no_swap()
    {
        using var h = HarnessWithOther();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.Text("one").Text("two");
        using var session = h.NewSession(model: "o/m");
        await session.RunAsync("hello", Token);

        session.SwitchModel("llama/local");
        await session.RunAsync("again", Token);

        Assert.Equal("llama/qwen3.8", session.Model.Name);
        Assert.DoesNotContain(Notices(h), n => n.StartsWith("The server of llama"));
    }

    [Fact]
    public async Task Resuming_with_a_single_name_from_another_provider_is_no_swap()
    {
        using var h = HarnessWithOther();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.Text("one").Text("two");
        string id;
        using (var first = h.NewSession(model: "o/m"))
        {
            await first.RunAsync("hello", Token);
            id = first.Id;
        }

        using var resumed = KitsuneCode.Core.Agent.AgentSession.Resume(h.Services(), h.Sink, id, null, "llama/local");
        await resumed.RunAsync("again", Token);

        Assert.Equal("llama/qwen3.8", resumed.Model.Name);
        Assert.DoesNotContain(Notices(h), n => n.StartsWith("The server of llama"));
    }

    [Fact]
    public async Task A_single_title_model_is_asked_for_before_the_title_call_and_an_offline_one_makes_no_call()
    {
        foreach (bool online in new[] { true, false })
        {
            using var h = new SessionHarness(paths =>
            {
                File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"defaults\":", "\"titles\": \"generated\", \"titleModel\": \"srv/old-name\", \"defaults\":"));
                SessionHarness.AddProviderFile(paths, "srv", Single);
            }) { GenerateTitles = true };
            h.Provider.ListedModel = online ? "qwen3.8" : null;
            h.Provider.Text("answer").Text("A Title");
            using var session = h.NewSession();
            await session.RunAsync("hello", Token);
            await session.TitleTask;

            if (online)
            {
                Assert.Equal("srv/qwen3.8", h.Provider.Requests[1].Model.Name);
                Assert.Equal("qwen3.8", h.Provider.Requests[1].Model.Id);
                Assert.Equal("A Title", session.Info.Title);
            }
            else
            {
                Assert.Single(h.Provider.Requests);
            }
        }
    }

    [Fact]
    public void The_models_offered_for_delegation_use_the_loaded_names_once_each()
    {
        using var h = HarnessWithOther();
        SessionHarness.AddProviderFile(h.Paths, "srv", Single);
        var config = ConfigLoader.Load(h.Paths);
        config.App.ServerModels["llama"] = SingleModel.From("llama", "qwen3.8", null);
        config.App.ServerModels["srv"] = SingleModel.From("srv", "gemma", null);
        var agent = System.Text.Json.JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "delegateModels": ["llama/local", "o/m", "srv/x", "srv/y", "o/gone"] }""", ConfigLoader.JsonOptions)!;

        var (allowed, gone) = SessionTools.DelegateModels(agent, "llama/qwen3.8", config);

        Assert.Equal(["llama/qwen3.8", "o/m", "srv/gemma"], allowed);
        Assert.Equal(["o/gone"], gone);
    }

    [Fact]
    public async Task Session_start_takes_any_name_of_its_own_single_model_with_its_levels_and_its_effort()
    {
        using var h = HarnessWithOther();
        var launcher = new RecordingLauncher();
        h.ChildLauncher = launcher;
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.Text("one");
        using var session = h.NewSession();
        await session.RunAsync("hello", Token);
        var config = ConfigLoader.Load(h.Paths);
        config.App.ServerModels["llama"] = session.ModelConfig;
        var agent = System.Text.Json.JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a" }""", ConfigLoader.JsonOptions)!;
        var tools = SessionTools.Create(session.Children!, agent, new KitsuneCode.Core.Tools.DenyingPermissionPrompt(), session.Permissions, config, session.Model.Name, () => "high");
        var start = tools.Single(t => t.Name == "session_start");
        Task<ToolResult> Call(object args) => start.ExecuteAsync(System.Text.Json.JsonSerializer.SerializeToElement(args), new ToolContext { WorkingFolder = h.Folder, SessionLogDir = h.Dir, CallId = "c" }, Token);

        Assert.Contains("Model 'llama/local' has no effort 'max'. Its efforts: low, high.", (await Call(new { prompt = "p", model = "llama/local", effort = "max" })).Output);
        Assert.Contains("is not one this agent may use", (await Call(new { prompt = "p", model = "o/m" })).Output);
        await Call(new { prompt = "p", model = "llama/local" });

        Assert.Equal("llama/local", Assert.Single(launcher.Starts).Model);
    }

    [Fact]
    public async Task A_sub_agent_asked_for_another_name_of_its_parents_single_model_runs_on_the_loaded_model_with_the_parents_effort()
    {
        using var h = Harness();
        h.Provider.ListedModel = "qwen3.8";
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.LoadedSlots = 1;
        h.Provider.Text("one").Text("sub answer").Text("sub answer two");
        using var session = h.NewSession();
        await session.RunAsync("hello", Token);
        session.SetReasoningEffort("high");
        var tool = new KitsuneCode.Core.Tools.BuiltIn.SubAgentTool(session, ConfigLoader.Load(h.Paths), _ => (null, null, null));
        Task<ToolResult> Call(object args) => tool.ExecuteAsync(System.Text.Json.JsonSerializer.SerializeToElement(args), new ToolContext { WorkingFolder = h.Folder, SessionLogDir = h.Dir, CallId = "c" }, Token);

        var inherited = await Call(new { tasks = new[] { "t" }, model = "llama/local" });
        var chosen = await Call(new { tasks = new[] { "t" }, model = "llama/whatever", effort = "low" });
        var wrong = await Assert.ThrowsAsync<KitsuneCode.Core.Tools.BuiltIn.ToolArgumentException>(() => Call(new { tasks = new[] { "t" }, model = "llama/local", effort = "max" }));

        Assert.False(inherited.IsError, inherited.Output);
        Assert.False(chosen.IsError, chosen.Output);
        Assert.Equal("Model 'llama/local' has no effort 'max'. Its efforts: low, high.", wrong.Message);
        Assert.Equal(["llama/qwen3.8", "llama/qwen3.8"], h.Provider.Requests.Skip(1).Select(r => r.Model.Name));
        Assert.Equal(["high", "low"], h.Provider.Requests.Skip(1).Select(r => r.ReasoningEffort));
    }

    // ---- kc itself
    [Fact]
    public async Task Kc_providers_lists_the_loaded_model_with_what_the_server_reports_and_an_offline_one_as_offline()
    {
        using var server = new FakeModelServer
        {
            Loaded = "C:\\models\\Qwen3-8B.gguf",
            Props = """{ "modalities": { "vision": false }, "default_generation_settings": { "n_ctx": 131072, "params": { "n_predict": -1 } }, "chat_template_caps": { "reasoning_effort_levels": ["low", "high"] } }""",
        };
        using var h = Harness(server.BaseUrl);
        SessionHarness.AddProviderFile(h.Paths, "gone", Single.Replace("127.0.0.1:1", $"127.0.0.1:{FakeModelServer.FreePort()}"));

        var text = await KcProcess.RunWithErrorsAsync(h.Dir, h.Paths.Root, "providers");
        var json = await KcProcess.RunWithErrorsAsync(h.Dir, h.Paths.Root, "providers", "--json");

        Assert.Equal(0, text.Exit);
        Assert.Contains("llama  single  " + server.BaseUrl, text.Output);
        Assert.Contains("  llama/Qwen3-8B           ctx 131,072  out none  no images  efforts low, high  default", text.Output);
        Assert.Contains("  gone/(offline)           not answering", text.Output);
        var listed = JsonNode.Parse(json.Output)!;
        Assert.Equal("llama/Qwen3-8B", (string?)listed["defaultModel"]);
        var llama = listed["providers"]!.AsArray().Single(p => (string?)p!["name"] == "llama")!;
        Assert.Equal("single", (string?)llama["type"]);
        var model = llama["models"]!.AsArray().Single()!;
        Assert.Equal("llama/Qwen3-8B", (string?)model["name"]);
        Assert.Equal("C:\\models\\Qwen3-8B.gguf", (string?)model["id"]);
        Assert.True((bool)model["online"]!);
        Assert.Equal(131072, (int)model["contextWindow"]!);
        Assert.Null(model["maxOutputTokens"]);
        var gone = listed["providers"]!.AsArray().Single(p => (string?)p!["name"] == "gone")!["models"]!.AsArray().Single()!;
        Assert.Equal("gone/(offline)", (string?)gone["name"]);
        Assert.False((bool)gone["online"]!);
    }

    [Fact]
    public async Task A_headless_run_on_an_offline_single_model_fails_with_the_message_and_sends_nothing()
    {
        using var server = new FakeModelServer { Loaded = null };
        using var h = Harness(server.BaseUrl);

        var run = await KcProcess.RunWithInputAsync(h.Dir, h.Paths.Root, "hello", "run", "--cwd", h.Folder);

        Assert.Equal(1, run.Exit);
        Assert.Contains("does not answer", run.Output + run.Error);
        Assert.Contains("nothing was sent", run.Output + run.Error);
        Assert.Contains("/v1/models", server.Asked);
        Assert.DoesNotContain("/v1/chat/completions", server.Asked);
    }

    [Fact]
    public async Task A_headless_run_on_a_single_model_answers_from_the_loaded_model()
    {
        using var server = new FakeModelServer { Loaded = "qwen3.8" };
        using var h = Harness(server.BaseUrl);

        var run = await KcProcess.RunWithInputAsync(h.Dir, h.Paths.Root, "hello", "run", "--cwd", h.Folder, "--model", "llama/local");

        Assert.Equal(0, run.Exit);
        Assert.Contains("/v1/chat/completions", server.Asked);
        Assert.Contains("\"model\":\"llama/qwen3.8\"", run.Output);
    }

    private static SessionHarness Harness(string? baseUrl = null) =>
        new(paths => SessionHarness.EditLlama(paths, _ => baseUrl is null ? Single : Single.Replace("http://127.0.0.1:1/v1", baseUrl)));

    // ---- the probe
    private static OpenAIProvider Server(FakeHttp http) =>
        new("llama", new ProviderConfig { Type = ProviderType.Single, BaseUrl = "http://127.0.0.1:9931/v1" }, http.Client());

    private static async Task<ModelConfig> ProbeAsync(FakeHttp http)
    {
        var app = new AppConfig { Providers = { ["llama"] = new ProviderConfig { Type = ProviderType.Single, BaseUrl = "http://127.0.0.1:9931/v1" } } };
        var server = Server(http);
        var model = await SingleModel.ProbeAsync(app, new OneProvider(server), "llama", Token);
        Assert.Same(model, app.ServerModels["llama"]);
        return model;
    }

    // ---- the session follows the server
    private static string[] Notices(SessionHarness h) => [.. h.Sink.Of<Notice>().Select(n => n.Message)];

    /// <summary>A single harness with an openai provider <c>o</c> (model <c>o/m</c>) beside it.</summary>
    private static SessionHarness HarnessWithOther()
    {
        var h = Harness();
        SessionHarness.AddProviderFile(h.Paths, "o", """{ "connection": { "type": "openai", "baseUrl": "http://o/v1" }, "models": { "m": { "id": "m", "contextWindow": 4096 } } }""");
        return h;
    }

    private sealed class OneProvider(IChatProvider provider) : IProviderFactory
    {
        public IChatProvider For(string providerName) => provider;
    }

    private sealed class RecordingLauncher : KitsuneCode.Core.Sessions.IChildLauncher
    {
        public List<KitsuneCode.Core.Sessions.ChildStart> Starts { get; } = [];

        public Task<string> StartAsync(KitsuneCode.Core.Sessions.ChildStart start, CancellationToken cancellationToken)
        {
            Starts.Add(start);
            throw new KitsuneCode.Core.Agent.SessionException("not started in this test");
        }

        public bool IsRunning(string sessionId) => false;
    }
}
