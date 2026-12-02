using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A long single turn that fills the context: compaction frees room mid-turn, an overflow is retried, and a turn that can't fit ends as <c>context</c>.</summary>
public class ContextRescueTests
{
    [Fact]
    public async Task A_single_turn_that_crosses_the_threshold_compacts_its_older_steps_and_carries_on()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Step(100, 20)).Reply(Step(600, 20)).Reply(Text("SUMMARY", 700)).Reply(Text("done", 200));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        Assert.Equal("auto", Assert.Single(h.Sink.Of<CompactionHappened>()).Trigger);
        Assert.Empty(h.Sink.Of<RunError>());
    }

    [Fact]
    public async Task The_steps_kept_are_limited_by_size_not_only_by_count()
    {
        using var h = TinyWindow();

        // Three steps, fewer than KeepSteps; the first holds almost everything. It is the one that goes.
        h.Provider.Reply(Step(100, 4000)).Reply(Step(300, 10)).Reply(Step(600, 10)).Reply(Text("SUMMARY", 700)).Reply(Text("done", 200));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Single(h.Sink.Of<CompactionHappened>());
        var summaryRequest = h.Provider.Requests[3];
        Assert.True(summaryRequest.NoToolCalls);
        Assert.Equal(1, summaryRequest.Messages.Count(m => m.Role == Role.Assistant && m.ToolCalls.Any()));
    }

    [Fact]
    public async Task A_context_overflow_error_compacts_and_retries_the_step()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Step(100, 20)).Reply(Step(200, 20))
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "request exceeds the available context size"))
            .Reply(Text("SUMMARY", 300)).Reply(Text("done", 150));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        Assert.Equal("overflow", Assert.Single(h.Sink.Of<CompactionHappened>()).Trigger);
    }

    [Fact]
    public async Task A_reply_cut_off_by_the_window_compacts_like_an_overflow()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Step(100, 20)).Reply(Step(200, 20)).Reply(Cut(990, 10)).Reply(Text("SUMMARY", 300)).Reply(Text("done", 150));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        Assert.Equal("overflow", Assert.Single(h.Sink.Of<CompactionHappened>()).Trigger);
    }

    [Fact]
    public async Task A_turn_that_cannot_be_made_to_fit_ends_as_context_with_exit_code_6()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Step(100, 20)).Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "request exceeds the available context size"));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("context", ExitCode.Context, 6), (result.Finish, result.ExitCode, ExitCode.Context));
        var error = Assert.Single(h.Sink.Of<RunError>());
        Assert.False(error.Retryable);
        Assert.Contains("context is full", error.Message);
        Assert.Equal(("context", 6), (h.Sink.Of<RunDone>().Single().Finish, h.Sink.Of<RunDone>().Single().Exit));
    }

    [Fact]
    public async Task A_reply_cut_off_by_the_window_with_nothing_to_compact_ends_as_context_not_length()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Cut(990, 10));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("context", 6), (result.Finish, result.ExitCode));
    }

    [Fact]
    public async Task A_reply_cut_off_by_the_output_limit_alone_is_still_a_length_finish()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Cut(100, 400));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("length", result.Finish);
    }

    [Fact]
    public async Task A_summary_request_that_overflows_too_ends_the_run_as_context_not_error()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Step(100, 20)).Reply(Step(100, 20))
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "request exceeds the available context size"))
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "the summary request exceeds the available context size"));
        using var session = h.NewSession("small");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("context", ExitCode.Context), (result.Finish, result.ExitCode));
        Assert.Equal("context", h.Sink.Of<RunDone>().Single().Finish);
    }

    private static SessionHarness TinyWindow()
    {
        var h = new SessionHarness(paths =>
        {
            File.WriteAllText(Path.Combine(paths.ProvidersDir, "llama.json"), File.ReadAllText(Path.Combine(paths.ProvidersDir, "llama.json")).Replace("\"contextWindow\": 131072", "\"contextWindow\": 1000"));
            File.WriteAllText(Path.Combine(paths.AgentsDir, "small.json"), """
                { "name": "small", "systemPrompt": "sys", "environment": false, "tools": { "bulk": "allow" }, "compaction": { "at": 0.5, "keepTurns": 1 } }
                """);
        });
        h.Tools.Add(new BulkTool());
        return h;
    }

    private static ProviderEvent[] Step(long prompt, int n) =>
        [new ToolCallBegun(0, "c", "bulk"), new ToolCallArguments(0, $$"""{"n":{{n}}}"""), new CallFinished("tool_calls", new ProviderUsage(prompt, 0, 10, null, null, null))];

    private static ProviderEvent[] Text(string text, long prompt) =>
        [new TextChunk(text), new CallFinished("stop", new ProviderUsage(prompt, 0, 10, null, null, null))];

    private static ProviderEvent[] Cut(long prompt, long output) =>
        [new TextChunk("partial"), new CallFinished("length", new ProviderUsage(prompt, 0, output, null, null, null))];

    /// <summary>Returns <c>n</c> characters, so a test can make one step much bigger than the others.</summary>
    private sealed class BulkTool : ITool
    {
        public string Name => "bulk";
        public string Description => "Returns n characters.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"n":{"type":"integer"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult(new string('x', input.GetProperty("n").GetInt32())));
    }
}
