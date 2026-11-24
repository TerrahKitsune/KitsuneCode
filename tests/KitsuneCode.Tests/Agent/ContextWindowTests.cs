using System.Net;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Agent;

/// <summary>Where the context window comes from: the model's config, then what the llama.cpp server reports, else unknown.</summary>
public class ContextWindowTests
{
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
}
