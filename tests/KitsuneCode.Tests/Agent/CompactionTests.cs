using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Agent;

public class CompactionTests
{
    [Fact]
    public async Task A_full_context_compacts_before_the_next_call_and_keeps_history()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 600))
            .Reply(Reply("SUMMARY OF ONE AND TWO", 700)).Reply(Reply("three", 200));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        await session.RunAsync("third", CancellationToken.None);

        var summaryRequest = h.Provider.Requests[2];
        Assert.Equal(["first", "one", "second", "two", AgentSession.DefaultCompactionPrompt], summaryRequest.Messages.Select(m => m.Text));
        var after = h.Provider.Requests[3].Messages;
        Assert.Equal(2, after.Count);
        Assert.StartsWith("This conversation was compacted. Summary of the earlier part:\n\nSUMMARY OF ONE AND TWO", after[0].Text);
        Assert.Equal("third", after[1].Text);

        var stored = h.Store.Messages(session.Id);
        Assert.Equal(["first", "one", "second", "two", "third", string.Empty, "three"], stored.Select(m => m.Text));
        var compaction = stored[5].Parts.OfType<CompactionPart>().Single();
        Assert.Equal(("auto", 5), (compaction.Trigger, compaction.KeepFromSeq));
        Assert.Equal("auto", h.Sink.Of<CompactionHappened>().Single().Trigger);

        var export = SessionExporter.Export(h.Store, session.Id);
        var parts = export["messages"]!.AsArray().SelectMany(m => m!["parts"]!.AsArray()).ToList();
        Assert.Contains(parts, p => (string?)p!["type"] == "compaction" && (string?)p["summary"] == "SUMMARY OF ONE AND TWO");
        Assert.Equal(7, export["messages"]!.AsArray().Count);
    }

    [Fact]
    public async Task Hooks_supply_instructions_and_receive_the_summary()
    {
        string bash = ShellDetector.Detect().Path!.Replace("\\", "\\\\");
        using var dir = new TempDir();
        string log = dir.Combine("post.json").Replace('\\', '/');
        string pre = dir.File("pre.sh", "#!/bin/bash\necho '{\"hookSpecificOutput\":{\"hookEventName\":\"PreCompact\",\"additionalContext\":\"KEEP THE QUEST\"}}'\n").Replace('\\', '/');
        string post = dir.File("post.sh", $"#!/bin/bash\ncat > {log}\n").Replace('\\', '/');
        string start = dir.File("start.sh", "#!/bin/bash\ngrep -q '\"source\":\"compact\"' && echo '{\"hookSpecificOutput\":{\"additionalContext\":\"AFTER COMPACT\"}}'\n").Replace('\\', '/');
        using var h = TinyWindow($$"""
            { "PreCompact": [ { "command": "\"{{bash}}\" {{pre}}" } ], "PostCompact": [ { "command": "\"{{bash}}\" {{post}}" } ],
              "SessionStart": [ { "command": "\"{{bash}}\" {{start}}" } ] }
            """);
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 100)).Reply(Reply("THE SUMMARY", 100)).Reply(Reply("three", 100));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.True(await session.CompactAsync("manual", CancellationToken.None));
        await session.RunAsync("third", CancellationToken.None);

        Assert.Equal("KEEP THE QUEST", h.Provider.Requests[2].Messages[^1].Text);
        var input = JsonNode.Parse(File.ReadAllText(log))!;
        Assert.Equal(("PostCompact", "manual", "THE SUMMARY"), ((string?)input["hook_event_name"], (string?)input["trigger"], (string?)input["compact_summary"]));
        Assert.Equal(1000, (int)input["context_window"]!);
        Assert.Equal(32768, (int)input["max_output_tokens"]!);
        Assert.True(input["context_tokens"]!.GetValueKind() == System.Text.Json.JsonValueKind.Number);
        Assert.Equal("sys\n\nAFTER COMPACT", h.Provider.Requests[3].SystemPrompt);
    }

    [Fact]
    public async Task After_a_compaction_the_shown_context_size_is_an_estimate_of_the_new_context_until_the_next_call_and_the_stats_count_the_summary_call()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 400)).Reply(Reply("two", 900)).Reply(Reply("SUMMARY", 950)).Reply(Reply("three", 120));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.Equal(900, session.ContextTokens);

        Assert.True(await session.CompactAsync("manual", CancellationToken.None));

        Assert.InRange(session.ContextTokens, 1, 400);
        Assert.Equal(session.ContextTokens, SessionStatus.Of(session, running: false, waiting: null, pid: 1).ContextTokens);
        await session.RunAsync("third", CancellationToken.None);
        Assert.Equal(120, session.ContextTokens);
        Assert.Equal(400 + 900 + 950 + 120, new SessionControl(h.Paths, h.Store).Stats(session.Id).Tokens.Prompt);
    }

    [Fact]
    public async Task Overflow_compacts_and_retries_once()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two")
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "the request exceeds the available context size"))
            .Text("SUMMARY").Text("three");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        var result = await session.RunAsync("third", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("overflow", h.Sink.Of<CompactionHappened>().Single().Trigger);
        Assert.Equal("three", h.Store.Messages(session.Id)[^1].Text);

        // The retry sent the rebuilt context, not the full one.
        var retried = h.Provider.Requests[^1].Messages;
        Assert.StartsWith("This conversation was compacted.", retried[0].Text);
        Assert.DoesNotContain(retried, m => m.Text == "first");
    }

    [Fact]
    public async Task Mid_turn_compaction_happens_once_and_keeps_the_turns_thinking()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 100))
            .Reply(Call("c1", 600, "SIG-TURN"))
            .Reply(Reply("SUMMARY", 100))
            .Reply(Call("c2", 600)).Reply(Call("c3", 600))
            .Reply(Reply("done", 700));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        var result = await session.RunAsync("second", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(6, h.Provider.Requests.Count);
        Assert.Single(h.Sink.Of<CompactionHappened>());
        Assert.Single(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Nothing to compact"));
        var afterCompaction = h.Provider.Requests[3].Messages;
        Assert.StartsWith("This conversation was compacted.", afterCompaction[0].Text);
        Assert.Equal(["SIG-TURN"], afterCompaction.SelectMany(m => m.Parts.OfType<ReasoningPart>()).Select(r => r.Signature));
    }

    [Fact]
    public async Task A_server_that_reports_no_usage_still_compacts_by_the_size_of_the_text()
    {
        using var h = TinyWindow();
        string longReply = new('x', 1200);
        h.Provider.Reply(Reply(longReply, 0)).Reply(Reply(longReply, 0)).Reply(Reply("SUMMARY", 0)).Reply(Reply("three", 0));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.True(session.ContextEstimate >= 600, $"{session.ContextEstimate} should count both replies");

        await session.RunAsync("third", CancellationToken.None);

        Assert.Single(h.Sink.Of<CompactionHappened>());
    }

    [Fact]
    public async Task A_manual_compaction_that_throws_ends_as_an_error_run()
    {
        using var h = new SessionHarness();
        File.WriteAllText(Path.Combine(h.Paths.AgentsDir, "lost.json"), """{ "name": "lost", "systemPrompt": "sys", "compaction": { "promptFile": "C:/no/such/prompt.md" } }""");
        h.Provider.Text("one").Text("two");
        using var session = h.NewSession("lost");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);

        var result = await session.CompactRunAsync(CancellationToken.None);

        Assert.Equal(("error", ExitCode.Failure), (result.Finish, result.ExitCode));
        Assert.Contains(h.Sink.Of<RunError>(), e => e.Message.Contains("compaction prompt file"));
        Assert.Equal("error", h.Sink.Of<RunDone>().Last().Finish);
    }

    [Fact]
    public async Task An_empty_summary_leaves_the_history_as_it_is()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two").Text(string.Empty).Text("three");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.False(await session.CompactAsync("manual", CancellationToken.None));
        await session.RunAsync("third", CancellationToken.None);

        Assert.DoesNotContain(h.Store.Messages(session.Id), m => m.Parts.OfType<CompactionPart>().Any());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("empty summary"));
        Assert.Equal(["first", "one", "second", "two", "third"], h.Provider.Requests[3].Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task A_single_turn_has_nothing_to_compact()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        Assert.False(await session.CompactAsync("manual", CancellationToken.None));
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Nothing to compact"));
    }

    [Fact]
    public async Task A_summary_cut_off_by_the_output_limit_is_not_accepted()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 100))
            .Reply(new TextChunk("HALF A SUMMARY"), new CallFinished("length", new ProviderUsage(100, 0, 10, null, null, null)));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);

        Assert.False(await session.CompactAsync("manual", CancellationToken.None));

        Assert.Empty(h.Sink.Of<CompactionHappened>());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("cut off by the output limit"));
        Assert.DoesNotContain(h.Store.Messages(session.Id), m => m.Parts.OfType<CompactionPart>().Any());
    }

    [Fact]
    public async Task The_summary_call_is_stored_as_a_compaction_call_and_never_as_the_conversations_last_call()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 400)).Reply(Reply("SUMMARY", 900));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.True(await session.CompactAsync("manual", CancellationToken.None));

        var usage = h.Store.Usage(session.Id);
        var summary = usage.Last();
        Assert.Equal(AgentSession.CompactionPurpose, summary.Purpose);
        Assert.Equal(400 + 10, usage.Last(u => u.Purpose.Length == 0).PromptTokens + usage.Last(u => u.Purpose.Length == 0).OutputTokens);
    }

    [Fact]
    public async Task A_cancelled_PostCompact_hook_leaves_the_context_estimate_of_the_compacted_history()
    {
        string bash = ShellDetector.Detect().Path!.Replace("\\", "\\\\");
        using var dir = new TempDir();
        string slow = dir.File("slow.sh", "#!/bin/bash\nsleep 30\n").Replace('\\', '/');
        using var h = TinyWindow($$"""{ "PostCompact": [ { "command": "\"{{bash}}\" {{slow}}", "timeoutMs": 60000 } ] }""");
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 100)).Reply(Reply("SUMMARY", 100));
        using var session = h.NewSession("small");
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        long before = session.ContextEstimate;

        using var cancel = new CancellationTokenSource();
        var compacting = session.CompactAsync("manual", cancel.Token);
        await Wait.UntilAsync(() => h.Store.Messages(session.Id).Any(m => m.Parts.OfType<CompactionPart>().Any()), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compacting);

        Assert.True(session.ContextEstimate < before, $"{session.ContextEstimate} should be below {before}");
    }

    /// <summary>A harness whose model has a 1000-token window, compacting at 50% and keeping one turn.</summary>
    private static SessionHarness TinyWindow(string hooks = "{}") => new(paths =>
    {
        File.WriteAllText(Path.Combine(paths.ProvidersDir, "llama.json"), File.ReadAllText(Path.Combine(paths.ProvidersDir, "llama.json")).Replace("\"contextWindow\": 131072", "\"contextWindow\": 1000"));
        File.WriteAllText(Path.Combine(paths.AgentsDir, "small.json"), $$"""
            { "name": "small", "systemPrompt": "sys", "environment": false, "compaction": { "at": 0.5, "keepTurns": 1 }, "hooks": {{hooks}} }
            """);
    });

    private static ProviderEvent[] Reply(string text, long prompt) =>
        [new TextChunk(text), new CallFinished("stop", new ProviderUsage(prompt, 0, 10, null, null, null))];

    private static ProviderEvent[] Call(string callId, long prompt, string? signature = null) =>
    [
        .. signature is null ? Array.Empty<ProviderEvent>() : [new ReasoningChunk("thinking"), new ReasoningSigned(signature)],
        new ToolCallBegun(0, callId, "nothing"), new ToolCallArguments(0, "{}"),
        new CallFinished("tool_calls", new ProviderUsage(prompt, 0, 10, null, null, null)),
    ];
}
