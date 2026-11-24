using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>Import from opencode's config format.</summary>
public class OpencodeImportTests
{
    const string Placeholder = "YOUR_API_KEY";

    // The shape of the user's example, with a comment (opencode.jsonc) and fewer models.
    const string Example = """
        {
          // QwenCloud
          "$schema": "https://opencode.ai/config.json",
          "provider": {
            "qwencloud-token-plan-personal": {
              "npm": "@ai-sdk/anthropic",
              "name": "QwenCloud",
              "options": { "baseURL": "https://token-plan.maas.qwencloudapi.com/apps/anthropic/v1", "apiKey": "YOUR_API_KEY" },
              "models": {
                "auto": { "name": "Auto", "modalities": { "input": ["text"], "output": ["text"] }, "limit": { "context": 1000000, "output": 393216 } },
                "qwen4-max": { "name": "Qwen4 Max", "modalities": { "input": ["text", "image"], "output": ["text"] }, "limit": { "context": 1000000, "output": 262144 } },
                "glm-5.3": { "id": "glm-5.3-real", "name": "GLM-5.3", "limit": { "context": 202752 }, "options": { "thinking": true } }
              }
            }
          }
        }
        """;

    [Fact]
    public void The_example_maps_to_an_anthropic_provider_with_its_models_limits_and_vision()
    {
        var plan = OpencodeImport.Parse(Example);

        Assert.Empty(plan.Skipped);
        var provider = Assert.Single(plan.Providers);
        Assert.Equal("qwencloud-token-plan-personal", provider.Name);
        Assert.Equal(ProviderType.Anthropic, provider.Type);
        Assert.Equal("https://token-plan.maas.qwencloudapi.com/apps/anthropic/v1", provider.BaseUrl);
        var models = provider.Models.ToDictionary(m => m.Key, m => m.Entry);
        Assert.Equal(["auto", "glm-5.3-real", "qwen4-max"], models.Keys.Order()); // an id field is the key and id
        // A model without an image modality leaves vision unset, so kc goes on detecting it.
        Assert.Equal(("auto", 1000000, 393216, null), (models["auto"].Id, models["auto"].ContextWindow, models["auto"].MaxOutputTokens, models["auto"].Vision));
        Assert.Equal((262144, true), (models["qwen4-max"].MaxOutputTokens, models["qwen4-max"].Vision));
        Assert.Equal((202752, null, null), (models["glm-5.3-real"].ContextWindow, models["glm-5.3-real"].MaxOutputTokens, models["glm-5.3-real"].Vision));
        Assert.All(models.Values, m => Assert.Null(m.ReasoningLevels)); // reasoning options are dropped
        Assert.All(models.Values, m => Assert.True(m.Disabled)); // every imported model starts disabled
    }

    [Fact]
    public void Written_files_hold_the_provider_and_models_and_never_the_placeholder_key()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        var store = new ProviderStore(paths);
        var provider = OpencodeImport.Parse(Example).Providers.Single();

        var result = OpencodeImport.Apply(store, paths, provider, provider.Name, "{env:QWEN_KEY}", null, _ => null);

        Assert.Equal(3, result.Added.Count);
        var app = ConfigLoader.Load(paths).App;
        Assert.Equal(ProviderType.Anthropic, app.Providers[provider.Name].Type);
        Assert.Equal("{env:QWEN_KEY}", app.Providers[provider.Name].ApiKey!.Reference);
        Assert.True(app.Models["qwen4-max"].Vision);
        Assert.Equal(393216, app.Models["auto"].MaxOutputTokens);
        Assert.All(app.Models.Values, m => Assert.True(m.Disabled));
        Assert.Empty(app.AvailableModels); // none can be used until the user enables it
        store.SetDisabled("qwen4-max", false);
        Assert.Equal(["qwen4-max"], ConfigLoader.Load(paths).App.AvailableModels);
        foreach (var file in Directory.GetFiles(dir.Path, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Placeholder, File.ReadAllText(file));
    }


    [Theory]
    [InlineData(@"C:\Users\me\example.txt", @"C:\Users\me\example.txt")]
    [InlineData("\"C:\\Users\\me\\example.txt\"", @"C:\Users\me\example.txt")]
    [InlineData("  \"C:\\Users\\me\\my file.txt\"  ", @"C:\Users\me\my file.txt")]
    [InlineData("'/home/me/x.json'", "/home/me/x.json")]
    [InlineData("\"\"C:\\x.txt\"\"", @"C:\x.txt")]
    public void A_pasted_path_loses_its_surrounding_quotes_and_spaces(string typed, string expected) =>
        Assert.Equal(expected, OpencodeImport.CleanPath(typed));

    [Fact]
    public void The_whole_import_works_on_an_example_file_pasted_with_quotes()
    {
        using var dir = new TempDir();
        string example = dir.File("example.txt", Example);
        var paths = new KitsunePaths(dir.Combine("config"));

        var plan = OpencodeImport.Parse(File.ReadAllText(OpencodeImport.CleanPath($"\"{example}\"")));

        Assert.Empty(plan.Skipped);
        var provider = Assert.Single(plan.Providers);
        Assert.Equal(ProviderType.Anthropic, provider.Type);
        Assert.Equal(3, provider.Models.Count);
        var result = OpencodeImport.Apply(new ProviderStore(paths), paths, provider, provider.Name, "{env:QWEN_KEY}", null, _ => null);
        Assert.Equal(3, result.Added.Count);
        var app = ConfigLoader.Load(paths).App;
        Assert.All(app.Models.Values, m => Assert.True(m.Disabled));
        Assert.Equal(262144, app.Models["qwen4-max"].MaxOutputTokens);
        Assert.True(app.Models["qwen4-max"].Vision);
        Assert.Null(app.Models["glm-5.3-real"].Vision);
        foreach (var file in Directory.GetFiles(paths.Root, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("YOUR_API_KEY", File.ReadAllText(file));
    }
    [Fact]
    public void A_pasted_key_is_saved_to_the_key_file_as_in_add_provider()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        var provider = OpencodeImport.Parse(Example).Providers.Single();

        OpencodeImport.Apply(new ProviderStore(paths), paths, provider, "qwen", null, "sk-real-key-1", _ => null);

        Assert.Equal("sk-real-key-1", File.ReadAllText(dir.Combine("providers", "qwen.key")));
        Assert.DoesNotContain("sk-real-key-1", File.ReadAllText(dir.Combine("providers", "qwen.json")));
    }

    [Fact]
    public void Openai_packages_become_openai_and_any_other_package_is_skipped_with_a_note()
    {
        var plan = OpencodeImport.Parse("""
            { "provider": {
                "a": { "npm": "@ai-sdk/openai-compatible", "options": { "baseURL": "http://a/v1" }, "models": { "m": {} } },
                "b": { "npm": "@ai-sdk/openai", "options": { "baseURL": "http://b/v1" }, "models": {} },
                "c": { "npm": "@ai-sdk/google", "options": { "baseURL": "http://c/v1" }, "models": { "g": {} } } } }
            """);

        Assert.Equal(["a", "b"], plan.Providers.Select(p => p.Name));
        Assert.All(plan.Providers, p => Assert.Equal(ProviderType.OpenAI, p.Type));
        var note = Assert.Single(plan.Skipped);
        Assert.Contains("c:", note);
        Assert.Contains("@ai-sdk/google", note);
        Assert.Contains("only speaks the openai and anthropic formats", note);
    }

    [Theory]
    [InlineData("""{ "models": {} }""")]
    [InlineData("""{ "provider": {} }""")]
    [InlineData("""[ 1, 2 ]""")]
    [InlineData("""{ "provider": { "x": { "npm": "@ai-sdk/openai", "models": {} } } }""")]
    [InlineData("""{ "provider": { "x": { "npm": "@ai-sdk/openai", "options": { "baseURL": "http://x" } } } }""")]
    [InlineData("""{ "provider": { "x": "nope" } }""")]
    [InlineData("not json at all")]
    public void A_file_that_is_not_an_opencode_config_is_refused_with_a_message(string text)
    {
        var e = Assert.Throws<OpencodeImportException>(() => OpencodeImport.Parse(text));
        Assert.False(string.IsNullOrWhiteSpace(e.Message));
    }

    [Fact]
    public void A_provider_name_that_exists_is_refused_and_nothing_is_overwritten()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        dir.File("providers/qwen.json", """{ "connection": { "type": "openai", "baseUrl": "http://mine/v1" }, "models": {} }""");
        string before = File.ReadAllText(dir.Combine("providers", "qwen.json"));
        var provider = OpencodeImport.Parse(Example).Providers.Single();

        var e = Assert.Throws<ProviderStoreException>(() => OpencodeImport.Apply(new ProviderStore(paths), paths, provider, "qwen", null, null, _ => null));

        Assert.Contains("exists already", e.Message);
        Assert.Equal(before, File.ReadAllText(dir.Combine("providers", "qwen.json")));
    }

    [Fact]
    public void A_model_key_that_exists_is_renamed_or_skipped_as_asked()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        var store = new ProviderStore(paths);
        store.AddProvider("mine", ProviderType.OpenAI, "http://mine/v1", null, null);
        store.AddModel("mine", "auto", new ModelEntry("mine-auto"));
        store.AddModel("mine", "qwen4-max", new ModelEntry("mine-max"));
        var provider = OpencodeImport.Parse(Example).Providers.Single();
        var asked = new List<string>();

        var result = OpencodeImport.Apply(store, paths, provider, "qwen", null, null, taken =>
        {
            asked.Add(taken);
            return taken == "auto" ? "qwen-auto" : null; // rename one, skip the other
        });

        Assert.Equal(["auto", "qwen4-max"], asked.Order());
        Assert.Equal(["glm-5.3-real", "qwen-auto"], result.Added.Order());
        Assert.Equal(["qwen4-max"], result.Skipped);
        var app = ConfigLoader.Load(paths).App;
        Assert.Equal("mine-auto", app.Models["auto"].Id); // the existing model is untouched
        Assert.Equal("auto", app.Models["qwen-auto"].Id);
        Assert.Equal("qwen", app.Models["qwen-auto"].Provider);
        Assert.Equal("mine-max", app.Models["qwen4-max"].Id);
    }


    [Fact]
    public void A_model_added_by_hand_stays_enabled_unlike_an_imported_one()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        var store = new ProviderStore(paths);
        store.AddProvider("p", ProviderType.OpenAI, "http://p/v1", null, null);
        store.AddModel("p", "picked", new ModelEntry("picked"));
        Assert.Equal(["picked"], ConfigLoader.Load(paths).App.AvailableModels);
        Assert.DoesNotContain("disabled", File.ReadAllText(dir.Combine("providers", "p.json")));
    }
    [Fact]
    public void A_renamed_key_that_is_taken_too_is_asked_again()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        var store = new ProviderStore(paths);
        store.AddProvider("mine", ProviderType.OpenAI, "http://mine/v1", null, null);
        store.AddModel("mine", "auto", new ModelEntry("a"));
        store.AddModel("mine", "other", new ModelEntry("b"));
        var provider = OpencodeImport.Parse(Example).Providers.Single();
        var answers = new Queue<string>(["other", "free"]);

        var result = OpencodeImport.Apply(store, paths, provider, "qwen", null, null, _ => answers.Dequeue());

        Assert.Contains("free", result.Added);
        Assert.Empty(answers);
    }

    [Fact]
    public void A_provider_kc_does_not_speak_is_skipped_even_when_it_has_no_base_url()
    {
        var plan = OpencodeImport.Parse("""
            { "provider": {
                "local": { "npm": "@ai-sdk/google", "models": { "m": {} } },
                "ok": { "npm": "@ai-sdk/openai-compatible", "options": { "baseURL": "http://127.0.0.1:1/v1" }, "models": { "m": {} } } } }
            """);

        Assert.Equal(["ok"], plan.Providers.Select(p => p.Name));
        Assert.Contains("local", Assert.Single(plan.Skipped));
    }
}
