using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>Provider files, the one-time move out of the config, and what <see cref="ProviderStore"/> may write.</summary>
public class ProviderFileTests
{
    const string Llama = """
        {
          // hand-written
          "connection": { "type": "openai", "baseUrl": "http://127.0.0.1:9931/v1", "apiKey": "{file:C:/AI/llama/api-key.txt}" },
          "models": { "local": { "id": "local", "contextWindow": 131072 }, "big": { "id": "big", "disabled": true } }
        }
        """;
    const string Cloud = """{ "connection": { "type": "openai", "baseUrl": "https://cloud/v1" }, "models": { "qwen": { "id": "qwen-max" } } }""";

    static KitsunePaths Home(TempDir dir) => new(dir.Path);

    // ---- loading

    [Fact]
    public void Provider_files_in_both_formats_load_with_their_models_the_disabled_flag_and_the_file_name_as_the_provider()
    {
        using var dir = new TempDir();
        dir.File("providers/llama.jsonc", Llama);
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.json", """{ "defaults": { "model": "local" } }""");

        var app = ConfigLoader.Load(Home(dir)).App;

        Assert.Equal(["cloud", "llama"], app.Providers.Keys.Order());
        Assert.Equal("llama", app.Models["local"].Provider);
        Assert.Equal("cloud", app.Models["qwen"].Provider);
        Assert.True(app.Models["big"].Disabled);
        Assert.False(app.IsAvailable("big"));
        Assert.True(app.IsAvailable("qwen"));
        Assert.Equal(["local", "qwen"], app.AvailableModels);
        Assert.EndsWith("llama.jsonc", app.ProviderFiles["llama"]);
    }

    [Fact]
    public void A_model_key_used_in_two_files_is_a_config_error_naming_both()
    {
        using var dir = new TempDir();
        dir.File("providers/a.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x" } } }""");
        dir.File("providers/b.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "y" } } }""");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));

        Assert.Contains("a.json", e.Message);
        Assert.Contains("b.json", e.Message);
        Assert.Contains("'m'", e.Message);
    }

    [Fact]
    public void An_unavailable_default_model_stops_startup_naming_it_and_why()
    {
        using var disabled = new TempDir();
        disabled.File("providers/llama.json", Llama);
        disabled.File("config.json", """{ "defaults": { "model": "big" } }""");
        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(disabled)));
        Assert.Contains("'big'", e.Message);
        Assert.Contains("disabled", e.Message);
        Assert.Contains("llama.json", e.Message);

        using var missing = new TempDir();
        missing.File("providers/llama.json", Llama);
        missing.File("config.json", """{ "defaults": { "model": "ghost" } }""");
        var gone = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(missing)));
        Assert.Contains("'ghost'", gone.Message);
    }

    // ---- the one-time move

    const string Old = """
        {
          // the old shape
          "providers": { "llama": { "type": "openai", "baseUrl": "http://127.0.0.1:9931/v1", "apiKey": "{file:C:/AI/llama/api-key.txt}" },
                         "cloud": { "type": "openai", "baseUrl": "https://cloud/v1" } },
          "models": { "local": { "provider": "llama", "id": "local", "contextWindow": 1000 }, "qwen": { "provider": "cloud", "id": "qwen-max" } },
          "defaults": { "agent": "build", "model": "local" }, "retries": 4
        }
        """;

    [Fact]
    public void A_json_config_is_moved_into_provider_files_after_a_backup_and_a_second_run_finds_nothing_to_move()
    {
        using var dir = new TempDir();
        string config = dir.File("config.json", Old);

        var app = ConfigLoader.Load(Home(dir)).App;

        Assert.Equal(["local", "qwen"], app.AvailableModels);
        Assert.Equal(4, app.Retries);
        Assert.Equal("llama", app.Models["local"].Provider);
        Assert.Equal(Old, File.ReadAllText(config + ".bak"));
        var moved = JsonNode.Parse(File.ReadAllText(dir.Combine("providers", "llama.json")))!.AsObject();
        Assert.Equal("http://127.0.0.1:9931/v1", (string?)moved["connection"]!["baseUrl"]);
        Assert.Null(moved["models"]!["local"]!["provider"]); // the file is the provider
        var rewritten = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        Assert.False(rewritten.ContainsKey("providers"));
        Assert.False(rewritten.ContainsKey("models"));
        Assert.Equal("local", (string?)rewritten["defaults"]!["model"]);

        string before = File.ReadAllText(config);
        ConfigLoader.Load(Home(dir));
        Assert.Equal(before, File.ReadAllText(config));
        Assert.Single(Directory.GetFiles(dir.Path, "config.json.bak*"));
    }

    [Fact]
    public void A_jsonc_config_is_left_untouched_and_the_move_stops_with_the_message_every_time()
    {
        using var dir = new TempDir();
        string config = dir.File("config.jsonc", Old);

        var first = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));
        Assert.Contains("providers and models now live in providers", first.Message);
        Assert.Contains("remove them from config.jsonc", first.Message);
        Assert.Equal(Old, File.ReadAllText(config));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.bak*"));
        Assert.Equal(["cloud.json", "llama.json"], Directory.GetFiles(dir.Combine("providers")).Select(Path.GetFileName).Order());
        string moved = File.ReadAllText(dir.Combine("providers", "llama.json"));

        var again = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));
        Assert.Equal(first.Message, again.Message);
        Assert.Equal(moved, File.ReadAllText(dir.Combine("providers", "llama.json")));
        Assert.Equal(Old, File.ReadAllText(config));

        // once the user has removed them from the file, it loads
        File.WriteAllText(config, "// mine\n{ \"defaults\": { \"model\": \"local\" } }");
        Assert.Equal(["local", "qwen"], ConfigLoader.Load(Home(dir)).App.AvailableModels);
    }

    [Fact]
    public void A_model_that_names_a_provider_the_config_lacks_is_an_error_and_nothing_is_moved()
    {
        using var dir = new TempDir();
        dir.File("config.json", """{ "providers": {}, "models": { "m": { "provider": "nope", "id": "x" } } }""");
        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));
        Assert.Contains("models.m.provider", e.Message);
        Assert.False(Directory.Exists(dir.Combine("providers")) && Directory.GetFiles(dir.Combine("providers")).Length > 0);
    }

    // ---- writing

    static KitsunePaths Managed(TempDir dir)
    {
        dir.File("providers/llama.json", Llama.Replace("// hand-written\n", ""));
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.json", """{ "defaults": { "model": "local" } }""");
        return Home(dir);
    }

    [Fact]
    public void Add_remove_enable_and_disable_change_the_json_file_and_indent_it()
    {
        using var dir = new TempDir();
        var paths = Managed(dir);
        var store = new ProviderStore(paths);

        store.AddModel("cloud", "qwen-plus", new ModelEntry("qwen-plus", ContextWindow: 8000, ReasoningLevels: ["low", "high"], ReasoningEffort: "low"));
        var app = ConfigLoader.Load(paths).App;
        Assert.Equal(8000, app.Models["qwen-plus"].ContextWindow);
        Assert.Equal("cloud", app.Models["qwen-plus"].Provider);
        Assert.Null(app.Models["qwen-plus"].Vision); // what nothing was told about stays unset
        Assert.Contains("\n  ", File.ReadAllText(dir.Combine("providers", "cloud.json"))); // indented

        store.SetDisabled("qwen", true);
        Assert.False(ConfigLoader.Load(paths).App.IsAvailable("qwen"));
        store.SetDisabled("qwen", false);
        Assert.True(ConfigLoader.Load(paths).App.IsAvailable("qwen"));
        Assert.DoesNotContain("disabled", File.ReadAllText(dir.Combine("providers", "cloud.json")));

        store.RemoveModel("qwen-plus");
        Assert.False(ConfigLoader.Load(paths).App.Models.ContainsKey("qwen-plus"));

        store.AddProvider("anth", ProviderType.Anthropic, "", "{env:ANTHROPIC_API_KEY}", null);
        Assert.Equal(ProviderType.Anthropic, ConfigLoader.Load(paths).App.Providers["anth"].Type);
        store.RemoveProvider("anth");
        Assert.False(File.Exists(dir.Combine("providers", "anth.json")));

        store.AddModel("cloud", "other", new ModelEntry("o"));
        store.SetDefaultModel("other");
        Assert.Equal("other", ConfigLoader.Load(paths).App.Defaults.Model);
    }

    [Fact]
    public void A_model_key_that_is_taken_and_a_bad_provider_name_are_refused()
    {
        using var dir = new TempDir();
        var store = new ProviderStore(Managed(dir));
        Assert.Contains("keys are unique", Assert.Throws<ProviderStoreException>(() => store.AddModel("cloud", "local", new ModelEntry("x"))).Message);
        Assert.Throws<ProviderStoreException>(() => store.AddProvider("bad name", ProviderType.OpenAI, "http://x", null, null));
        Assert.Contains("exists already", Assert.Throws<ProviderStoreException>(() => store.AddProvider("cloud", ProviderType.OpenAI, "http://x", null, null)).Message);
    }

    [Fact]
    public void Every_write_to_a_jsonc_provider_or_config_is_refused_with_the_message_and_changes_nothing()
    {
        using var dir = new TempDir();
        dir.File("providers/hand.jsonc", Llama);
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.jsonc", "// mine\n{ \"defaults\": { \"model\": \"qwen\" } }");
        var paths = Home(dir);
        var store = new ProviderStore(paths);
        string before = File.ReadAllText(dir.Combine("providers", "hand.jsonc"));
        const string Refused = "hand.jsonc has comments: edit it by hand, or rename it to .json to manage it here";

        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.AddModel("hand", "new", new ModelEntry("n"))).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.RemoveModel("local")).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.SetDisabled("local", true)).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.SetDisabled("big", false)).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.RemoveProvider("hand")).Message);
        Assert.Contains("config.jsonc has comments", Assert.Throws<ProviderStoreException>(() => store.SetDefaultModel("qwen")).Message);

        Assert.Equal(before, File.ReadAllText(dir.Combine("providers", "hand.jsonc")));
        Assert.Equal("// mine\n{ \"defaults\": { \"model\": \"qwen\" } }", File.ReadAllText(dir.Combine("config.jsonc")));
        Assert.Equal(["cloud.json", "hand.jsonc"], Directory.GetFiles(dir.Combine("providers")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void The_default_model_cant_be_removed_or_disabled_and_neither_can_its_provider_go()
    {
        using var dir = new TempDir();
        var store = new ProviderStore(Managed(dir));

        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.RemoveModel("local")).Message);
        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.SetDisabled("local", true)).Message);
        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.RemoveProvider("llama")).Message);
        // any other model may go, even one an agent names
        store.SetDisabled("qwen", true);
        store.RemoveModel("qwen");
        store.RemoveProvider("cloud");
        Assert.True(ConfigLoader.Load(Home(dir)).App.IsAvailable("local"));
    }

    // ---- pasted keys

    const string Pasted = "sk-pasted-KEY-VALUE-987";

    [Fact]
    public void A_pasted_key_goes_to_a_private_key_file_and_the_provider_file_only_refers_to_it()
    {
        using var dir = new TempDir();
        var paths = Home(dir);
        new ProviderStore(paths).AddProvider("cloud", ProviderType.OpenAI, "https://cloud/v1", null, Pasted);

        string keyFile = dir.Combine("providers", "cloud.key");
        Assert.Equal(Pasted, File.ReadAllText(keyFile));
        Assert.True(KeyFile.IsPrivate(keyFile));
        foreach (var file in Directory.GetFiles(dir.Path, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain(Pasted, File.ReadAllText(file));
        var reference = ConfigLoader.Load(paths).App.Providers["cloud"].ApiKey!;
        Assert.Equal(SecretKind.File, reference.Kind);
        Assert.Equal(Pasted, reference.Resolve());
        Assert.DoesNotContain(Pasted, reference.ToString());
    }

    [Fact]
    public void Removing_the_provider_deletes_its_key_file_unless_another_provider_uses_it()
    {
        using var dir = new TempDir();
        var paths = Home(dir);
        var store = new ProviderStore(paths);
        store.AddProvider("one", ProviderType.OpenAI, "http://one/v1", null, Pasted);
        store.AddProvider("two", ProviderType.OpenAI, "http://two/v1", "{file:" + dir.Combine("providers", "one.key").Replace('\\', '/') + "}", null);

        store.RemoveProvider("one");
        Assert.True(File.Exists(dir.Combine("providers", "one.key"))); // two still refers to it

        store.RemoveProvider("two");
        Assert.False(File.Exists(dir.Combine("providers", "one.key")));

        store.AddProvider("three", ProviderType.OpenAI, "http://three/v1", null, Pasted);
        store.RemoveProvider("three");
        Assert.False(File.Exists(dir.Combine("providers", "three.key")));
    }

    [Fact]
    public void A_key_reference_to_a_file_outside_providers_is_never_deleted()
    {
        using var dir = new TempDir();
        string mine = dir.File("my-key.txt", Pasted);
        var store = new ProviderStore(Home(dir));
        store.AddProvider("one", ProviderType.OpenAI, "http://one/v1", "{file:" + mine.Replace('\\', '/') + "}", null);
        store.RemoveProvider("one");
        Assert.True(File.Exists(mine));
    }

    // ---- bootstrap

    [Fact]
    public void The_bootstrap_sequence_ends_with_a_default_model_that_a_session_can_use()
    {
        using var dir = new TempDir();
        var paths = Home(dir);
        Core.Setup.FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });
        Assert.Null(ConfigLoader.Load(paths).App.DefaultModelName);

        TestProviders.Bootstrap(paths);

        var app = ConfigLoader.Load(paths).App;
        Assert.Equal("local", app.DefaultModelName);
        Assert.Equal("local", app.Defaults.Model);
        Assert.Equal(["local"], app.AvailableModels);
    }
}
