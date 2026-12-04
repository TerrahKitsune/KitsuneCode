using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>Provider files, a config that still has the old shape, and what <see cref="ProviderStore"/> may write.</summary>
public class ProviderFileTests
{
    private const string Llama = """
        {
          // hand-written
          "connection": { "type": "openai", "baseUrl": "http://127.0.0.1:1/v1", "apiKey": "{env:KITSUNECODE_TEST_KEY}" },
          "models": { "local": { "id": "local", "contextWindow": 131072 }, "big": { "id": "big", "disabled": true } }
        }
        """;

    private const string Cloud = """{ "connection": { "type": "openai", "baseUrl": "https://cloud/v1" }, "models": { "qwen": { "id": "qwen-max" } } }""";

    // ---- pasted keys
    private const string Pasted = "sk-pasted-KEY-VALUE-987";

    // ---- loading
    [Fact]
    public void Provider_files_in_both_formats_load_with_their_models_the_disabled_flag_and_the_file_name_as_the_provider()
    {
        using var dir = new TempDir();
        dir.File("providers/llama.jsonc", Llama);
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.json", """{ "defaults": { "model": "llama/local" } }""");

        var app = ConfigLoader.Load(Home(dir)).App;

        Assert.Equal(["cloud", "llama"], app.Providers.Keys.Order());
        Assert.Equal("llama", app.Models["llama/local"].Provider);
        Assert.Equal("cloud", app.Models["cloud/qwen"].Provider);
        Assert.True(app.Models["llama/big"].Disabled);
        Assert.False(app.IsAvailable("llama/big"));
        Assert.True(app.IsAvailable("cloud/qwen"));
        Assert.Equal(["cloud/qwen", "llama/local"], app.AvailableModels);
        Assert.EndsWith("llama.jsonc", app.ProviderFiles["llama"]);
    }

    [Fact]
    public void The_same_key_in_two_files_loads_as_two_models_named_by_their_providers_and_a_key_with_a_slash_resolves_by_its_full_name()
    {
        using var dir = new TempDir();
        dir.File("providers/a.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x" }, "team/x": { "id": "t" } } }""");
        dir.File("providers/b.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "y" } } }""");

        var config = ConfigLoader.Load(Home(dir));

        Assert.Equal(["a/m", "a/team/x", "b/m"], config.App.AvailableModels);
        Assert.Equal(("a", "m", "x"), (config.Model("a/m").Provider, config.Model("a/m").Key, config.Model("a/m").Id));
        Assert.Equal("y", config.Model("b/m").Id);
        Assert.Equal(("a", "team/x"), (config.Model("a/team/x").Provider, config.Model("a/team/x").Key));
    }

    [Fact]
    public void A_name_without_a_provider_is_refused_and_the_error_names_the_full_names_that_have_that_key()
    {
        using var dir = new TempDir();
        dir.File("providers/a.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "x" } } }""");
        dir.File("providers/b.json", """{ "connection": { "type": "anthropic" }, "models": { "m": { "id": "y" } } }""");
        var config = ConfigLoader.Load(Home(dir));

        var e = Assert.Throws<ConfigException>(() => config.Model("m"));
        Assert.Contains("no model named 'm'", e.Message);
        Assert.Contains("use a/m or b/m", e.Message);
        Assert.DoesNotContain("use", Assert.Throws<ConfigException>(() => config.Model("nothing")).Message.Replace("no model named", string.Empty));
        Assert.False(config.App.IsAvailable("m"));
        Assert.True(config.App.IsAvailable("b/m"));
    }

    [Fact]
    public void An_unavailable_default_model_stops_startup_naming_it_and_why()
    {
        using var disabled = new TempDir();
        disabled.File("providers/llama.json", Llama);
        disabled.File("config.json", """{ "defaults": { "model": "llama/big" } }""");
        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(disabled)));
        Assert.Contains("'llama/big'", e.Message);
        Assert.Contains("disabled", e.Message);
        Assert.Contains("llama.json", e.Message);

        using var missing = new TempDir();
        missing.File("providers/llama.json", Llama);
        missing.File("config.json", """{ "defaults": { "model": "llama/ghost" } }""");
        var gone = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(missing)));
        Assert.Contains("'llama/ghost'", gone.Message);
    }

    // ---- the old shape
    [Theory]
    [InlineData("config.json", "providers")]
    [InlineData("config.jsonc", "providers")]
    [InlineData("config.json", "models")]
    public void Providers_or_models_in_the_config_are_an_error_naming_the_provider_files_and_nothing_is_written(string name, string key)
    {
        using var dir = new TempDir();
        string text = "// old\n{ \"" + key + "\": {}, \"defaults\": { \"agent\": \"build\" } }";
        string config = dir.File(name, text);

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));

        Assert.Equal(config, e.File);
        Assert.Contains("providers and models now live in providers\\<name>.json; move them there", e.Message);
        Assert.Equal(text, File.ReadAllText(config));
        Assert.False(Directory.Exists(dir.Combine("providers")));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.bak*"));
    }

    [Fact]
    public void Add_remove_enable_and_disable_change_the_json_file_and_indent_it()
    {
        using var dir = new TempDir();
        var paths = Managed(dir);
        var store = new ProviderStore(paths);

        store.AddModel("cloud", "qwen-plus", new ModelEntry("qwen-plus", ContextWindow: 8000, ReasoningLevels: ["low", "high"], ReasoningEffort: "low"));
        var app = ConfigLoader.Load(paths).App;
        Assert.Equal(8000, app.Models["cloud/qwen-plus"].ContextWindow);
        Assert.Equal("cloud", app.Models["cloud/qwen-plus"].Provider);
        Assert.Null(app.Models["cloud/qwen-plus"].Vision); // what nothing was told about stays unset
        Assert.Contains("\n  ", File.ReadAllText(dir.Combine("providers", "cloud.json"))); // indented

        store.SetDisabled("cloud/qwen", true);
        Assert.False(ConfigLoader.Load(paths).App.IsAvailable("cloud/qwen"));
        store.SetDisabled("cloud/qwen", false);
        Assert.True(ConfigLoader.Load(paths).App.IsAvailable("cloud/qwen"));
        Assert.DoesNotContain("disabled", File.ReadAllText(dir.Combine("providers", "cloud.json")));

        store.RemoveModel("cloud/qwen-plus");
        Assert.False(ConfigLoader.Load(paths).App.Models.ContainsKey("cloud/qwen-plus"));

        store.AddProvider("anth", ProviderType.Anthropic, string.Empty, "{env:ANTHROPIC_API_KEY}", null);
        Assert.Equal(ProviderType.Anthropic, ConfigLoader.Load(paths).App.Providers["anth"].Type);
        store.RemoveProvider("anth");
        Assert.False(File.Exists(dir.Combine("providers", "anth.json")));

        store.AddModel("cloud", "other", new ModelEntry("o"));
        store.SetDefaultModel("cloud/other");
        Assert.Equal("cloud/other", ConfigLoader.Load(paths).App.Defaults.Model);
    }

    [Fact]
    public void A_model_key_that_is_taken_and_a_bad_provider_name_are_refused()
    {
        using var dir = new TempDir();
        var store = new ProviderStore(Managed(dir));
        var clash = Assert.Throws<ProviderStoreException>(() => store.AddModel("cloud", "qwen", new ModelEntry("x"))).Message;
        Assert.Equal("The model key 'qwen' is already used in cloud.json.", clash);
        store.AddModel("cloud", "local", new ModelEntry("x")); // another provider has a "local": only the same file counts
        Assert.Throws<ProviderStoreException>(() => store.AddProvider("bad name", ProviderType.OpenAI, "http://x", null, null));
        Assert.Contains("exists already", Assert.Throws<ProviderStoreException>(() => store.AddProvider("cloud", ProviderType.OpenAI, "http://x", null, null)).Message);
    }

    [Theory]
    [InlineData("127.0.0.1:9931/v1")]
    [InlineData("localhost:8080/v1")]
    [InlineData("ftp://host/v1")]
    public void A_base_url_the_loader_would_refuse_is_not_written(string baseUrl)
    {
        using var dir = new TempDir();
        var paths = Managed(dir);
        var store = new ProviderStore(paths);

        string refusal = Assert.Throws<ProviderStoreException>(() => store.AddProvider("typo", ProviderType.OpenAI, baseUrl, null, null)).Message;

        Assert.Equal("The base URL must start with http:// or https://.", refusal);
        Assert.False(File.Exists(Path.Combine(paths.ProvidersDir, "typo.json")));
        ConfigLoader.Load(paths);
    }

    [Fact]
    public void Every_write_to_a_jsonc_provider_or_config_is_refused_with_the_message_and_changes_nothing()
    {
        using var dir = new TempDir();
        dir.File("providers/hand.jsonc", Llama);
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.jsonc", "// mine\n{ \"defaults\": { \"model\": \"cloud/qwen\" } }");
        var paths = Home(dir);
        var store = new ProviderStore(paths);
        string before = File.ReadAllText(dir.Combine("providers", "hand.jsonc"));
        const string Refused = "hand.jsonc has comments: edit it by hand, or rename it to .json to manage it here";

        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.AddModel("hand", "new", new ModelEntry("n"))).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.RemoveModel("hand/local")).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.SetDisabled("hand/local", true)).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.SetDisabled("hand/big", false)).Message);
        Assert.Equal(Refused, Assert.Throws<ProviderStoreException>(() => store.RemoveProvider("hand")).Message);
        Assert.Contains("config.jsonc has comments", Assert.Throws<ProviderStoreException>(() => store.SetDefaultModel("cloud/qwen")).Message);

        Assert.Equal(before, File.ReadAllText(dir.Combine("providers", "hand.jsonc")));
        Assert.Equal("// mine\n{ \"defaults\": { \"model\": \"cloud/qwen\" } }", File.ReadAllText(dir.Combine("config.jsonc")));
        Assert.Equal(["cloud.json", "hand.jsonc"], Directory.GetFiles(dir.Combine("providers")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void The_title_model_cant_be_removed_or_disabled_and_neither_can_its_provider_go()
    {
        using var dir = new TempDir();
        var paths = Managed(dir);
        File.WriteAllText(paths.ConfigFile, """{ "defaults": { "model": "llama/local" }, "titleModel": "cloud/qwen" }""");
        var store = new ProviderStore(paths);

        Assert.Contains("title model", Assert.Throws<ProviderStoreException>(() => store.RemoveModel("cloud/qwen")).Message);
        Assert.Contains("title model", Assert.Throws<ProviderStoreException>(() => store.SetDisabled("cloud/qwen", true)).Message);
        Assert.Contains("title model", Assert.Throws<ProviderStoreException>(() => store.RemoveProvider("cloud")).Message);
        ConfigLoader.Load(paths); // still loads
    }

    [Theory]
    [InlineData("localhost:8080/v1")]
    [InlineData("ftp://host/v1")]
    [InlineData("/v1")]
    public void A_base_url_that_is_not_an_http_address_is_a_config_error(string baseUrl)
    {
        using var dir = new TempDir();
        dir.File("providers/bad.json", $"{{ \"connection\": {{ \"type\": \"openai\", \"baseUrl\": \"{baseUrl}\" }}, \"models\": {{}} }}");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Home(dir)));

        Assert.Contains("connection.baseUrl", e.Message);
    }

    [Fact]
    public void The_default_model_cant_be_removed_or_disabled_and_neither_can_its_provider_go()
    {
        using var dir = new TempDir();
        var store = new ProviderStore(Managed(dir));

        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.RemoveModel("llama/local")).Message);
        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.SetDisabled("llama/local", true)).Message);
        Assert.Contains("default model", Assert.Throws<ProviderStoreException>(() => store.RemoveProvider("llama")).Message);

        // any other model may go, even one an agent names
        store.SetDisabled("cloud/qwen", true);
        store.RemoveModel("cloud/qwen");
        store.RemoveProvider("cloud");
        Assert.True(ConfigLoader.Load(Home(dir)).App.IsAvailable("llama/local"));
    }

    [Fact]
    public void A_pasted_key_goes_to_a_private_key_file_and_the_provider_file_only_refers_to_it()
    {
        using var dir = new TempDir();
        var paths = Home(dir);
        new ProviderStore(paths).AddProvider("cloud", ProviderType.OpenAI, "https://cloud/v1", null, Pasted);

        string keyFile = dir.Combine("providers", "cloud.key");
        Assert.Equal(Pasted, File.ReadAllText(keyFile));
        Assert.True(OnlyTheCurrentUserCanReach(keyFile));
        foreach (var file in Directory.GetFiles(dir.Path, "*.json", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(Pasted, File.ReadAllText(file));
        }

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
        Assert.Equal("llama/local", app.DefaultModelName);
        Assert.Equal("llama/local", app.Defaults.Model);
        Assert.Equal(["llama/local"], app.AvailableModels);
    }

    private static KitsunePaths Home(TempDir dir) => new(dir.Path);

    /// <summary>Whether only the current user can reach the file.</summary>
    private static bool OnlyTheCurrentUserCanReach(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) == 0;
        }

        var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        return rules.Count == 1 && rules[0].AccessControlType == System.Security.AccessControl.AccessControlType.Allow
            && rules[0].IdentityReference.Equals(System.Security.Principal.WindowsIdentity.GetCurrent().User) && !rules[0].IsInherited;
    }

    // ---- writing
    private static KitsunePaths Managed(TempDir dir)
    {
        dir.File("providers/llama.json", Llama.Replace("// hand-written\n", string.Empty));
        dir.File("providers/cloud.json", Cloud);
        dir.File("config.json", """{ "defaults": { "model": "llama/local" } }""");
        return Home(dir);
    }
}
