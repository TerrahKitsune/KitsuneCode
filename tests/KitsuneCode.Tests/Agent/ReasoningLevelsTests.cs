using System.Net;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Agent;

/// <summary>Where a model's reasoning levels come from: its entry's <c>reasoningLevels</c> as an override, else what the llama.cpp server reports.</summary>
public class ReasoningLevelsTests
{
    // ---- /props
    [Fact]
    public async Task Props_with_levels_gives_them_in_the_order_reported_and_without_the_field_gives_none()
    {
        var with = await Provider(new FakeHttp().Respond(HttpStatusCode.OK,
            """{"model_path":"m.gguf","chat_template_caps":{"reasoning_effort_levels":["none","low","high"],"reasoning_effort_rejected":["medium"]}}""")).LoadedModelAsync(CancellationToken.None);
        Assert.Equal(["none", "low", "high"], with.ReasoningLevels);

        foreach (var props in new[] { """{"model_path":"m.gguf"}""", """{"chat_template_caps":{}}""", """{"chat_template_caps":{"reasoning_effort_levels":[]}}""", """{"chat_template_caps":{"reasoning_effort_levels":"low"}}""" })
        {
            Assert.Null((await Provider(new FakeHttp().Respond(HttpStatusCode.OK, props)).LoadedModelAsync(CancellationToken.None)).ReasoningLevels);
        }
    }

    // ---- the session
    [Fact]
    public async Task An_entry_without_levels_offers_the_servers_and_accepts_one_of_them_and_refuses_another()
    {
        using var h = WithoutEntryLevels();
        h.Provider.LoadedLevels = ["low", "high", "max"];
        using var session = h.NewSession("build", "llama/local");
        await session.LoadedModelLookup;

        Assert.Equal(["low", "high", "max"], session.ReasoningLevelNames);
        session.SetReasoningEffort("max");
        Assert.Equal("max", session.EffectiveEffort);
        var refused = Assert.Throws<SessionException>(() => session.SetReasoningEffort("medium"));
        Assert.Equal("'medium' is not a reasoning level of llama/local (low, high, max).", refused.Message);
    }

    [Fact]
    public async Task An_effort_set_while_the_lookup_is_still_asking_waits_for_it_and_is_checked_against_the_levels_it_returns()
    {
        var answer = new TaskCompletionSource();
        using var h = WithoutEntryLevels();
        h.Provider.LoadedLevels = ["low", "high"];
        h.Provider.LookupWait = answer.Task;
        using var session = h.NewSession("build", "llama/local");

        var set = Task.Run(() => session.SetReasoningEffort("max"), TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(set.IsCompleted);
        answer.SetResult();

        await Assert.ThrowsAsync<SessionException>(() => set);
        Assert.Null(session.ReasoningEffort);
    }

    [Fact]
    public async Task An_entry_with_levels_ignores_the_servers()
    {
        using var h = new SessionHarness();
        h.Provider.LoadedLevels = ["low", "high", "max"];
        using var session = h.NewSession("build", "llama/local");
        await session.LoadedModelLookup;

        Assert.Equal(["low", "medium", "high"], session.ReasoningLevelNames);
        session.SetReasoningEffort("medium");
        Assert.Throws<SessionException>(() => session.SetReasoningEffort("max"));
    }

    [Fact]
    public async Task Without_levels_from_either_there_are_none_and_nothing_is_checked()
    {
        using var h = WithoutEntryLevels();
        using var session = h.NewSession("build", "llama/local");
        await session.LoadedModelLookup;

        Assert.Null(session.ReasoningLevelNames);
        session.SetReasoningEffort("anything");
    }

    [Fact]
    public async Task A_model_switch_reads_the_levels_of_the_new_model()
    {
        using var h = WithoutEntryLevels();
        SessionHarness.AddModel(h.Paths, "second", """{ "id": "second" }""");
        h.Provider.LoadedLevels = ["low", "high"];
        using var session = h.NewSession("build", "llama/local");
        await session.LoadedModelLookup;
        Assert.Equal(["low", "high"], session.ReasoningLevelNames);

        h.Provider.LoadedLevels = ["a", "b", "c"];
        session.SwitchModel("llama/second");
        await session.LoadedModelLookup;
        Assert.Equal(["a", "b", "c"], session.ReasoningLevelNames);
    }

    private static SessionHarness WithoutEntryLevels() => new(paths => SessionHarness.EditLlama(paths, text =>
        text.Replace(", \"reasoningLevels\": [\"low\", \"medium\", \"high\"], \"reasoningEffort\": \"low\"", string.Empty)));

    private static OpenAIProvider Provider(FakeHttp http) =>
        new("llama", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:9931/v1" }, http.Client());
}
