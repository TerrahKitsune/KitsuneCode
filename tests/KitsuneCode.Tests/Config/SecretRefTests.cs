using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;

namespace KitsuneCode.Tests.Config;

public class SecretRefTests
{
    const string Value = "sk-test-SECRET-VALUE-123";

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
        finally { Environment.SetEnvironmentVariable(name, null); }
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
    public void Resolved_value_never_reaches_logs_or_config_errors()
    {
        using var dir = new TempDir();
        string file = dir.File("key.txt", Value);
        var secret = SecretRef.Parse($"{{file:{file}}}");
        _ = secret.Resolve();

        var log = new FileLog(dir.Combine("logs", "session.log"));
        log.Write($"provider llama apiKey={secret}");
        log.Write("request failed", new SecretException($"rejected {secret}"));
        Assert.DoesNotContain(Value, System.IO.File.ReadAllText(log.Path));

        dir.File("config.json", $$"""{ "providers": { "x": { "type": "anthropic", "apiKey": "{{Value}}" } } }""");
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Contains("providers.x.apiKey", error.Message);
        Assert.DoesNotContain(Value, error.Message);
    }
}
