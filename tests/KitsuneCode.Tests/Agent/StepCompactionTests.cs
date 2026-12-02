using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>Compaction inside one long turn, and the stubs of calls pruned by older versions.</summary>
public class StepCompactionTests
{
    [Fact]
    public async Task Big_tool_outputs_are_never_pruned_the_turn_compacts_by_summary_instead()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("big", 4000));
        h.Provider.Reply(Step("c1", "big", 1000)).Reply(Step("c2", "big", 2000)).Reply(Step("c3", "big", 3000)).Reply(Step("c4", "big", 6000))
            .Reply(Answer("SUMMARY")).Reply(Answer("done"));
        using var session = h.NewSession("long");
        var result = await session.RunAsync("work through it", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(6, h.Provider.Requests.Count); // four steps, the summary, the answer
        Assert.Equal("auto", Assert.Single(h.Sink.Of<CompactionHappened>()).Trigger);
        Assert.DoesNotContain(h.Sink.Of<Notice>(), n => n.Message.Contains("Pruned", StringComparison.OrdinalIgnoreCase));
        Assert.All(h.Provider.Requests[4].Messages.SelectMany(m => m.ToolCalls), c => Assert.Equal(new string('x', 4000), c.Output));
        Assert.All(h.Store.Messages(session.Id).SelectMany(m => m.ToolCalls), c => Assert.False(c.Pruned));
    }

    [Fact]
    public async Task Calls_pruned_by_older_versions_are_still_sent_as_their_stub_and_exported()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("big", 400));
        h.Provider.Reply(Step("c1", "big", 100)).Reply(Answer("first done")).Reply(Answer("second done"));
        string id;
        using (var session = h.NewSession("long"))
        {
            id = session.Id;
            await session.RunAsync("go", CancellationToken.None);
        }
        var assistant = h.Store.Messages(id).First(m => m.ToolCalls.Any());
        var call = assistant.ToolCalls.Single();
        call.Pruned = true;
        call.FullOutputPath = Path.Combine(h.Dir, "old-output.txt");
        h.Store.UpdateMessage(assistant);

        using (var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null))
        {
            await resumed.RunAsync("again", CancellationToken.None);
        }

        var sent = h.Provider.Requests[^1].Messages.SelectMany(m => m.ToolCalls).Single();
        Assert.Equal($"[output cleared to save context; full text in {call.FullOutputPath}]", sent.Output);
        Assert.Equal(new string('x', 400), h.Store.Messages(id).SelectMany(m => m.ToolCalls).Single().Output);
        var exported = SessionExporter.Export(h.Store, id)["messages"]!.AsArray().SelectMany(m => m!["parts"]!.AsArray())
            .Where(p => (string?)p!["type"] == "tool").Select(p => p!["pruned"]!.GetValue<bool>()).ToList();
        Assert.Equal([true], exported);
    }

    [Fact]
    public async Task One_long_turn_compacts_inside_the_turn_keeping_its_prompt_the_last_steps_and_a_continue_message()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("small", 20));
        h.Provider.Reply(Step("c1", "small", 100)).Reply(Step("c2", "small", 200)).Reply(Step("c3", "small", 300)).Reply(Step("c4", "small", 400))
            .Reply(Step("c5", "small", 6000))
            .Reply(Answer("SUMMARY OF STEPS 1 TO 3"))
            .Reply(Answer("finished"));
        using var session = h.NewSession("long");
        var result = await session.RunAsync("the original request", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var compaction = Assert.Single(h.Sink.Of<CompactionHappened>());
        Assert.Equal("auto", compaction.Trigger);
        Assert.Equal("SUMMARY OF STEPS 1 TO 3", compaction.Summary);

        var summaryRequest = h.Provider.Requests[5].Messages;
        Assert.Equal("the original request", summaryRequest[0].Text);
        Assert.Equal(AgentSession.DefaultCompactionPrompt, summaryRequest[^1].Text);

        var after = h.Provider.Requests[6].Messages;
        Assert.StartsWith("This conversation was compacted. Summary of the earlier part:\n\nSUMMARY OF STEPS 1 TO 3", after[0].Text);
        Assert.Equal("the original request", after[1].Text);
        Assert.Equal(["c4", "c5"], after.SelectMany(m => m.ToolCalls).Select(c => c.CallId));
        Assert.Equal(AgentSession.ContinueMessage, after[^1].Text);
        Assert.True(after[^1].Synthetic);
        Assert.Equal(5, after.Count); // summary, prompt, step 4, step 5, continue

        var marker = h.Store.Messages(session.Id).Single(m => m.Parts.OfType<CompactionPart>().Any()).Parts.OfType<CompactionPart>().Single();
        Assert.NotNull(marker.PromptSeq);
        var exported = SessionExporter.Export(h.Store, session.Id)["messages"]!.AsArray().SelectMany(m => m!["parts"]!.AsArray())
            .Single(p => (string?)p!["type"] == "compaction");
        Assert.Equal(marker.PromptSeq, exported!["promptSeq"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_kept_steps_keep_their_signed_thinking_for_Anthropic()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("small", 20));
        h.Provider.Reply(Step("c1", "small", 100, "SIG-1")).Reply(Step("c2", "small", 200, "SIG-2")).Reply(Step("c3", "small", 300, "SIG-3"))
            .Reply(Step("c4", "small", 6000, "SIG-4"))
            .Reply(Answer("SUMMARY")).Reply(Answer("finished"));
        using var session = h.NewSession("long");
        await session.RunAsync("go", CancellationToken.None);

        var after = h.Provider.Requests[5].Messages;
        Assert.Equal(["SIG-3", "SIG-4"], after.SelectMany(m => m.Parts.OfType<ReasoningPart>()).Select(r => r.Signature));
    }

    [Fact]
    public async Task A_context_overflow_inside_a_single_turn_compacts_and_retries()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("small", 20));
        h.Provider.Reply(Step("c1", "small", 100)).Reply(Step("c2", "small", 200)).Reply(Step("c3", "small", 300)).Reply(Step("c4", "small", 400))
            .Fail(new ProviderException(ProviderErrorKind.ContextOverflow, "too big"))
            .Reply(Answer("SUMMARY")).Reply(Answer("recovered"));
        using var session = h.NewSession("long");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("overflow", h.Sink.Of<CompactionHappened>().Single().Trigger);
        Assert.Equal("recovered", h.Store.Messages(session.Id)[^1].Text);
        var retried = h.Provider.Requests[^1].Messages;
        Assert.StartsWith("This conversation was compacted.", retried[0].Text);
        Assert.Equal(AgentSession.ContinueMessage, retried[^1].Text);
    }

    [Fact]
    public async Task Nothing_to_compact_is_said_when_the_turn_has_only_its_last_steps()
    {
        using var h = Window(keepSteps: 6);
        h.Tools.Add(new FixedTool("small", 20));
        h.Provider.Reply(Step("c1", "small", 6000)).Reply(Answer("done"));
        using var session = h.NewSession("long");
        await session.RunAsync("go", CancellationToken.None);

        Assert.Empty(h.Sink.Of<CompactionHappened>());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Nothing to compact"));
    }

    [Fact]
    public void Keep_steps_defaults_to_six_and_must_be_at_least_one()
    {
        using var plain = new SessionHarness();
        Assert.Equal(6, plain.Services().Config.Agent("build").Compaction.KeepSteps);

        using var bad = new SessionHarness(paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "bad.json"),
            """{ "name": "bad", "systemPrompt": "p", "compaction": { "keepSteps": 0 } }"""));
        Assert.Contains("compaction.keepSteps", Assert.Throws<KitsuneCode.Core.Config.ConfigException>(() => bad.Services()).Message);
    }

    /// <summary>A 10,000-token window compacting at 50%, an agent keeping the last <paramref name="keepSteps"/> steps.</summary>
    private static SessionHarness Window(int keepSteps) => new(paths =>
    {
        File.WriteAllText(Path.Combine(paths.ProvidersDir, "llama.json"), File.ReadAllText(Path.Combine(paths.ProvidersDir, "llama.json")).Replace("\"contextWindow\": 131072", "\"contextWindow\": 10000"));
        File.WriteAllText(Path.Combine(paths.AgentsDir, "long.json"), $$"""
            { "name": "long", "systemPrompt": "sys", "environment": false, "compaction": { "at": 0.5, "keepTurns": 1, "keepSteps": {{keepSteps}} } }
            """);
    });

    private static ProviderEvent[] Step(string callId, string tool, long prompt, string? signature = null) =>
    [
        .. signature is null ? Array.Empty<ProviderEvent>() : [new ReasoningChunk("thinking " + callId), new ReasoningSigned(signature)],
        new ToolCallBegun(0, callId, tool), new ToolCallArguments(0, "{}"),
        new CallFinished("tool_calls", new ProviderUsage(prompt, 0, 10, null, null, null)),
    ];

    private static ProviderEvent[] Answer(string text, long prompt = 100) =>
        [new TextChunk(text), new CallFinished("stop", new ProviderUsage(prompt, 0, 10, null, null, null))];

    private sealed class FixedTool(string name, int chars) : ITool
    {
        public string Name => name;
        public string Description => "Returns a fixed amount of text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult(new string('x', chars)));
    }
}
