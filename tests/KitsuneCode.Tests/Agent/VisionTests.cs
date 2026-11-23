using System.Net;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Agent;

public class VisionTests
{
    const string ModelOpus = "\"opus\": { \"provider\": \"anthropic\", \"id\": \"claude-opus-5-5\" },";

    /// <summary>The first-run config with <paramref name="visionJson"/> (for example <c>"vision": true,</c>) on the local model, plus an Anthropic model.</summary>
    static SessionHarness Harness(string visionJson = "") => new(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile)
        .Replace("\"id\": \"local\",", "\"id\": \"local\", " + visionJson)
        .Replace("\"providers\": {", "\"providers\": {\n    \"anthropic\": { \"type\": \"anthropic\", \"apiKey\": \"{env:KC_TEST_VISION_KEY}\" },")
        .Replace("\"models\": {", "\"models\": {\n    " + ModelOpus)));

    [Fact]
    public async Task Explicit_true_and_false_win_over_what_the_server_says()
    {
        using (var on = Harness("\"vision\": true,"))
        {
            on.Provider.LoadedVision = false;
            using var session = on.NewSession("build", "local");
            await session.LoadedModelLookup;
            Assert.True(session.Vision);
            Assert.Equal("config", session.VisionSource);
        }
        using var off = Harness("\"vision\": false,");
        off.Provider.LoadedVision = true;
        using var second = off.NewSession("build", "local");
        await second.LoadedModelLookup;
        Assert.False(second.Vision);
        Assert.Equal("config", second.VisionSource);
    }

    [Theory]
    [InlineData(true, true, "server")]
    [InlineData(false, false, "server")]
    [InlineData(null, false, "default")]
    public async Task Without_a_setting_the_server_decides_and_silence_means_no(bool? server, bool expected, string source)
    {
        using var h = Harness();
        h.Provider.LoadedVision = server;
        using var session = h.NewSession("build", "local");
        await session.LoadedModelLookup;

        Assert.Equal(expected, session.Vision);
        Assert.Equal(source, session.VisionSource);
    }

    [Fact]
    public async Task An_unreachable_server_gives_no_vision()
    {
        using var h = Harness();
        h.Provider.LookupFails = true;
        using var session = h.NewSession("build", "local");
        await session.LoadedModelLookup;

        Assert.False(session.Vision);
        Assert.Equal("default", session.VisionSource);
    }

    [Fact]
    public async Task Anthropic_models_default_to_vision_and_a_model_switch_resolves_again()
    {
        using var h = Harness();
        h.Provider.LoadedVision = false;
        using var session = h.NewSession("build", "local");
        await session.LoadedModelLookup;
        Assert.False(session.Vision);

        session.SwitchModel("opus");
        await session.LoadedModelLookup;
        Assert.True(session.Vision);
        Assert.Equal("Anthropic", session.VisionSource);

        h.Provider.LoadedVision = true;
        session.SwitchModel("local");
        await session.LoadedModelLookup;
        Assert.True(session.Vision);
        Assert.Equal("server", session.VisionSource);
    }

    [Fact]
    public async Task The_resolved_answer_reaches_the_provider_request()
    {
        using var h = Harness();
        h.Provider.LoadedVision = true;
        h.Provider.Text("ok");
        using var session = h.NewSession("build", "local");
        await session.RunAsync("hi", CancellationToken.None);

        Assert.True(h.Provider.Requests[0].Vision);
        Assert.Null(h.Provider.Requests[0].Config.Vision);
    }

    // ---- /props

    static OpenAIProvider Provider(FakeHttp http) =>
        new("llama", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:9931/v1" }, http.Client());

    [Theory]
    [InlineData("""{"model_path":"m.gguf","modalities":{"vision":true,"audio":false}}""", true)]
    [InlineData("""{"model_path":"m.gguf","modalities":{"vision":false}}""", false)]
    [InlineData("""{"model_path":"m.gguf","modalities":{}}""", null)]
    [InlineData("""{"model_path":"m.gguf"}""", null)]
    [InlineData("""{"model_path":"m.gguf","modalities":{"vision":"yes"}}""", null)]
    public async Task The_props_modalities_field_gives_vision_and_a_missing_one_gives_nothing(string props, bool? expected)
    {
        var info = await Provider(new FakeHttp().Respond(HttpStatusCode.OK, props)).LoadedModelAsync(CancellationToken.None);

        Assert.Equal(expected, info.Vision);
        Assert.Equal("m", info.Name);
    }

    [Fact]
    public async Task A_props_error_status_says_nothing_about_vision()
    {
        var info = await Provider(new FakeHttp().Respond(HttpStatusCode.Unauthorized, "{}")).LoadedModelAsync(CancellationToken.None);

        Assert.Equal(new LoadedModelInfo(null, null), info);
    }
}
