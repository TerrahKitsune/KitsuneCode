using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A summary request that comes back as a tool call, and what automatic compaction does about failures.</summary>
public class CompactionRetryTests
{
    [Fact]
    public async Task A_summary_that_comes_back_as_a_tool_call_is_asked_again_for_text_only_and_the_tools_stay_in_the_request()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 600)).Reply(ToolStep(700)).Reply(Text("THE SUMMARY", 700)).Reply(Text("two", 200));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);

        var requests = h.Provider.Requests;
        Assert.Equal([false, true, true, false], requests.Select(r => r.NoToolCalls));
        Assert.All(requests.Skip(1).Take(2), r => Assert.NotEmpty(r.Tools));
        Assert.DoesNotContain("Do not call any tool", requests[1].Messages[^1].Text);
        Assert.Contains("Do not call any tool", requests[2].Messages[^1].Text);
        Assert.Single(h.Sink.Of<CompactionHappened>());
        Assert.Empty(h.Sink.Of<RunError>());
    }

    [Fact]
    public async Task Three_failed_compactions_in_a_row_pause_automatic_compaction_with_a_notice_and_an_error_event()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 600));
        for (int failure = 1; failure <= 3; failure++)
        {
            h.Provider.Reply(ToolStep(700)).Reply(ToolStep(700)).Reply(ToolStep(600));
        }

        h.Provider.Reply(Text("done", 600));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        var result = await session.RunAsync("second", CancellationToken.None);

        Assert.Equal("stop", result.Finish);

        // Each failed attempt is two summary calls, retried at the next step boundary; the fourth boundary finds it paused.
        Assert.Equal(6, h.Provider.Requests.Count(r => r.NoToolCalls));
        Assert.Empty(h.Sink.Of<CompactionHappened>());
        var error = Assert.Single(h.Sink.Of<RunError>());
        Assert.False(error.Retryable);
        Assert.Contains("paused", error.Message);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("paused"));
        Assert.Equal(3, h.Sink.Of<Notice>().Count(n => n.Message.StartsWith("Compaction failed")));
    }

    [Fact]
    public async Task A_compaction_that_succeeds_after_a_failure_resets_the_count()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 600))
            .Reply(ToolStep(700)).Reply(ToolStep(700)).Reply(ToolStep(600))
            .Reply(Text("SUMMARY", 700)).Reply(ToolStep(600))
            .Reply(ToolStep(700)).Reply(ToolStep(700)).Reply(ToolStep(600))
            .Reply(ToolStep(700)).Reply(ToolStep(700)).Reply(Text("done", 600)).Reply(Text("done", 600)).Reply(Text("done", 600));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        var result = await session.RunAsync("second", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.NotEmpty(h.Sink.Of<CompactionHappened>());

        // Failures before and after a success: without the reset the count would reach 3 and the run would have paused.
        Assert.Empty(h.Sink.Of<RunError>());
    }

    [Fact]
    public async Task A_provider_error_in_an_automatic_compaction_is_a_failed_compaction_and_the_run_carries_on()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 600)).Fail(new ProviderException(ProviderErrorKind.Auth, "bad key")).Reply(Text("two", 200));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        var result = await session.RunAsync("second", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Empty(h.Sink.Of<RunError>());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Compaction failed") && n.Message.Contains("bad key"));
    }

    [Fact]
    public async Task Failed_summary_requests_are_stored_as_compaction_calls_not_as_the_conversations()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 100)).Reply(Text("two", 100)).Reply(ToolStep(700)).Reply(ToolStep(900));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.False(await session.CompactAsync("manual", CancellationToken.None));

        var usage = h.Store.Usage(session.Id);
        Assert.Equal([700, 900], usage.Where(u => u.Purpose == AgentSession.CompactionPurpose).Select(u => u.PromptTokens));
        Assert.Equal(100, usage.Last(u => u.Purpose.Length == 0).PromptTokens);
    }

    [Fact]
    public async Task The_overflow_path_asks_for_a_summary_without_tool_calls_and_retries_it_too()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Text("one", 100)).Reply(Text("two", 100))
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "too long"))
            .Reply(ToolStep(100)).Reply(Text("SUMMARY", 100)).Reply(Text("three", 100));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        var result = await session.RunAsync("third", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Equal("overflow", h.Sink.Of<CompactionHappened>().Single().Trigger);
        Assert.Equal([false, false, false, true, true, false], h.Provider.Requests.Select(r => r.NoToolCalls));
    }

    private static SessionHarness TinyWindow()
    {
        var h = new SessionHarness(paths =>
        {
            File.WriteAllText(Path.Combine(paths.ProvidersDir, "llama.json"), File.ReadAllText(Path.Combine(paths.ProvidersDir, "llama.json")).Replace("\"contextWindow\": 131072", "\"contextWindow\": 1000"));
            File.WriteAllText(Path.Combine(paths.AgentsDir, "small.json"), """
                { "name": "small", "systemPrompt": "sys", "environment": false, "tools": { "ping": "allow" }, "compaction": { "at": 0.5, "keepTurns": 1 } }
                """);
        });
        h.Tools.Add(new PingTool());
        return h;
    }

    private static ProviderEvent[] Text(string text, long prompt) =>
        [new TextChunk(text), new CallFinished("stop", new ProviderUsage(prompt, 0, 10, null, null, null))];

    /// <summary>A reply that calls a tool, which as the answer to a summary request is a failure.</summary>
    private static ProviderEvent[] ToolStep(long prompt) =>
        [new ToolCallBegun(0, "c", "ping"), new ToolCallArguments(0, "{}"), new CallFinished("tool_calls", new ProviderUsage(prompt, 0, 10, null, null, null))];

    private sealed class PingTool : ITool
    {
        public string Name => "ping";
        public string Description => "Pings.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(new ToolResult("pong"));
    }
}
