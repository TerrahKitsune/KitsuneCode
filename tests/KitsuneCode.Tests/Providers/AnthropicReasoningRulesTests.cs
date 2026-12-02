using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Providers;

public sealed class AnthropicReasoningRulesTests : IDisposable
{
    private static readonly ModelRef Opus = new("opus", "anthropic", "claude-opus-5-5");

    private static readonly ModelRef Sonnet = new("sonnet", "anthropic", "claude-sonnet-5-5");

    // The key variables these tests set are cleared when the class is done with them.
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("KC_TEST_ANTHROPIC_KEY2", null);
    }

    [Fact]
    public async Task Signed_thinking_goes_back_after_a_switch_between_anthropic_models()
    {
        Environment.SetEnvironmentVariable("KC_TEST_ANTHROPIC_KEY2", "x");
        var history = new List<Message>
        {
            new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Sonnet, Parts = { new TextPart { Text = "q" } } },
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Sonnet, Parts = { new ReasoningPart { Text = "t", Signature = "SONNET-SIG" }, new TextPart { Text = "a" } } },
            new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Opus, Parts = { new TextPart { Text = "q2" } } },
        };
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        var provider = new AnthropicProvider("anthropic", new ProviderConfig { Type = ProviderType.Anthropic, ApiKey = SecretRef.Parse("{env:KC_TEST_ANTHROPIC_KEY2}") }, http.Client());
        await foreach (var _ in provider.StreamAsync(new ChatRequest(Opus, new ModelConfig { Provider = "anthropic", Id = "claude-opus-5-5" }, "s", history, [], null), CancellationToken.None))
        {
        }
        var assistant = JsonNode.Parse(http.Bodies[0])!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(("thinking", "SONNET-SIG"), ((string?)assistant[0]!["type"], (string?)assistant[0]!["signature"]));
    }

    [Fact]
    public async Task Thinking_from_before_a_compaction_is_not_carried_into_the_rebuilt_context()
    {
        using var h = new SessionHarness();
        h.Provider.Reply(new ReasoningChunk("one"), new ReasoningSigned("SIG1"), new TextChunk("a1"), new CallFinished("stop", new ProviderUsage(1, 0, 1, null, null, null)))
            .Reply(new ReasoningChunk("two"), new ReasoningSigned("SIG2"), new TextChunk("a2"), new CallFinished("stop", new ProviderUsage(1, 0, 1, null, null, null)))
            .Text("SUMMARY")
            .Reply(new ReasoningChunk("three"), new ReasoningSigned("SIG3"), new TextChunk("a3"), new CallFinished("stop", new ProviderUsage(1, 0, 1, null, null, null)))
            .Text("a4");
        using var session = h.NewSession();
        await session.RunAsync("q1", CancellationToken.None);
        await session.RunAsync("q2", CancellationToken.None);
        Assert.True(await session.CompactAsync("manual", CancellationToken.None));
        await session.RunAsync("q3", CancellationToken.None);
        await session.RunAsync("q4", CancellationToken.None);

        var kept = h.Provider.Requests[4].Messages;
        Assert.Equal(["q2", "a2", "q3", "a3", "q4"], kept.Skip(1).Select(m => m.Text));
        var signatures = kept.SelectMany(m => m.Parts.OfType<ReasoningPart>()).Select(r => r.Signature).ToList();
        Assert.Equal(["SIG3"], signatures);
        Assert.Equal(3, h.Store.Messages(session.Id).SelectMany(m => m.Parts.OfType<ReasoningPart>()).Count(r => r.Signature is not null));
    }

    [Fact]
    public void Thinking_budgets_must_be_at_least_1024_and_below_max_output_tokens()
    {
        using var dir = new TempDir();
        dir.File("providers/a.json", """
            { "connection": { "type": "anthropic" },
              "models": { "haiku": { "id": "claude-haiku-4-5", "maxOutputTokens": 8000, "reasoningLevels": { "low": 512, "high": 4000 } } } }
            """);
        var error = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));
        Assert.Contains("models.haiku.reasoningLevels.low", error.Message);
    }
}
