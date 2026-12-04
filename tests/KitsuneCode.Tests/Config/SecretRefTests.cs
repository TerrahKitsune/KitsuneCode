using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

public class SecretRefTests
{
    private const string Value = "sk-test-SECRET-VALUE-123";

    [Fact]
    public void File_reference_resolves_trimmed_contents()
    {
        using var dir = new TempDir();
        string file = dir.File("key.txt", $"  {Value}\r\n");
        var secret = SecretRef.Parse($"{{file:{file}}}");

        Assert.Equal(SecretKind.File, secret.Kind);
        Assert.Equal(Value, secret.Resolve());
        Assert.DoesNotContain(Value, secret.ToString());
    }

    [Fact]
    public void Env_reference_resolves_the_variable()
    {
        string name = "KC_TEST_SECRET_" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable(name, Value);
        try
        {
            var secret = SecretRef.Parse($"{{env:{name}}}");
            Assert.Equal(Value, secret.Resolve());
            Assert.Equal($"{{env:{name}}}", secret.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void Missing_file_names_the_reference()
    {
        var secret = SecretRef.Parse("{file:C:/nowhere/kc-missing-key.txt}");
        var error = Assert.Throws<SecretException>(() => secret.Resolve());
        Assert.Contains("{file:C:/nowhere/kc-missing-key.txt}", error.Message);
    }

    [Fact]
    public void Missing_env_names_the_reference()
    {
        var secret = SecretRef.Parse("{env:KC_TEST_SURELY_UNSET_VARIABLE}");
        var error = Assert.Throws<SecretException>(() => secret.Resolve());
        Assert.Contains("KC_TEST_SURELY_UNSET_VARIABLE", error.Message);
    }

    [Fact]
    public void Plain_values_are_rejected_without_echoing_them()
    {
        var error = Assert.Throws<FormatException>(() => SecretRef.Parse(Value));
        Assert.DoesNotContain(Value, error.Message);
    }

    [Fact]
    public async Task Resolved_value_never_reaches_logs_events_the_store_or_config_errors()
    {
        using var dir = new TempDir();
        string file = dir.File("key.txt", Value);
        var secret = SecretRef.Parse($"{{file:{file}}}");
        _ = secret.Resolve();

        // A run whose provider rejects the resolved key: the error event, the session log and the store stay clean.
        using var h = new Agent.SessionHarness(paths => Agent.SessionHarness.EditLlama(paths, _ => $$"""
            { "connection": { "type": "openai", "baseUrl": "http://127.0.0.1:9/v1", "apiKey": "{file:{{file.Replace('\\', '/')}}}" },
              "models": { "local": { "id": "local" } } }
            """));
        var http = new Providers.FakeHttp()
            .Respond(System.Net.HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""") // the loaded-model lookup at session start
            .Respond(System.Net.HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""");
        var services = h.Services();
        var real = new Core.Agent.SessionServices { Config = services.Config, Store = services.Store, Tools = services.Tools, Providers = new Core.Providers.ProviderFactory(services.Config.App, http.Client()) };
        using (var session = Core.Agent.AgentSession.Create(real, h.Sink, h.Folder, null, null))
        {
            await session.RunAsync("hi", TestContext.Current.CancellationToken);
            Assert.All(http.Requests, r => Assert.Equal($"Bearer {Value}", r.Headers.Authorization!.ToString()));
        }
        Assert.Equal("API key rejected for provider llama.", h.Sink.Of<Core.Events.RunError>().Single().Message);
        foreach (var path in Directory.EnumerateFiles(h.Dir, "*", SearchOption.AllDirectories).Where(p => !p.EndsWith("key.txt")))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Assert.DoesNotContain(Value, new StreamReader(stream).ReadToEnd());
        }

        dir.File("providers/x.json", $$"""{ "connection": { "type": "anthropic", "apiKey": "{{Value}}" } }""");
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Contains("connection.apiKey", error.Message);
        Assert.DoesNotContain(Value, error.Message);
    }

    [Theory]
    [InlineData("{env:USER}:{env:PASS}")]
    [InlineData("{env:TOKEN:fallback}")]
    [InlineData("Bearer {file:C:/x/key.txt}")]
    public void Text_with_references_in_it_is_not_one_secret_reference(string text) =>
        Assert.False(SecretRef.TryParse(text, out _));

    [Fact]
    public void A_file_reference_with_a_relative_path_is_refused_rather_than_read_from_wherever_kc_started()
    {
        var error = Assert.Throws<SecretException>(() => SecretRef.Parse("{file:key.txt}").Resolve());
        Assert.Contains("absolute", error.Message);
    }

    [Fact]
    public void A_file_reference_that_starts_with_a_tilde_is_read_from_the_home_folder()
    {
        Assert.Equal(KitsunePaths.UserProfile + "/keys/x.key", KitsunePaths.Expand("~/keys/x.key"));
        Assert.Equal("C:/keys/~/x.key", KitsunePaths.Expand("C:/keys/~/x.key"));

        var error = Assert.Throws<SecretException>(() => SecretRef.Parse("{file:~/no-such-folder-kc-test/x.key}").Resolve());
        Assert.Contains("not found", error.Message);
    }
}
