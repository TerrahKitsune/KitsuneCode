using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>{env:NAME} and {env:NAME:default} references in configuration.</summary>
public class EnvReferenceTests
{
    [Theory]
    [InlineData("http://127.0.0.1:{env:KC_T_UNSET:8770}/mcp", "http://127.0.0.1:8770/mcp")]
    [InlineData("http://127.0.0.1:{env:KC_T_PORT}/mcp", "http://127.0.0.1:9999/mcp")]
    [InlineData("{env:KC_T_EMPTY:fallback}", "fallback")]
    [InlineData("a={env:KC_T_UNSET:http://x:1/y} b={env:KC_T_PORT}", "a=http://x:1/y b=9999")]
    public void Env_references_use_the_value_then_the_default(string text, string expected) =>
        Assert.Equal(expected, EnvReference.Expand(text, name => name switch { "KC_T_PORT" => "9999", "KC_T_EMPTY" => string.Empty, _ => null }));

    [Fact]
    public void An_unset_variable_without_a_default_is_an_error_naming_it()
    {
        var error = Assert.Throws<SecretException>(() => EnvReference.Expand("x{env:KC_T_NOPE}y", _ => null));
        Assert.Contains("KC_T_NOPE", error.Message);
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
}
