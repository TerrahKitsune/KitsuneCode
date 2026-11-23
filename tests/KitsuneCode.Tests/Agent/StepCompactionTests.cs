using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>Pruning and compaction inside one long turn.</summary>
public class StepCompactionTests
{
    sealed class FixedTool(string name, int chars) : ITool
    {
        public string Name => name;
        public string Description => "Returns a fixed amount of text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult(new string('x', chars)));
    }

    /// <summary>A 10,000-token window compacting at 50%, an agent keeping the last <paramref name="keepSteps"/> steps.</summary>
    static SessionHarness Window(int keepSteps) => new(paths =>
    {
        File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"contextWindow\": 131072", "\"contextWindow\": 10000"));
        File.WriteAllText(Path.Combine(paths.AgentsDir, "long.json"), $$"""
            { "name": "long", "systemPrompt": "sys", "environment": false, "compaction": { "at": 0.5, "keepTurns": 1, "keepSteps": {{keepSteps}} } }
            """);
    });

    static ProviderEvent[] Step(string callId, string tool, long prompt, string? signature = null) =>
    [
        .. signature is null ? Array.Empty<ProviderEvent>() : [new ReasoningChunk("thinking " + callId), new ReasoningSigned(signature)],
        new ToolCallBegun(0, callId, tool), new ToolCallArguments(0, "{}"),
        new CallFinished("tool_calls", new ProviderUsage(prompt, 0, 10, null, null, null)),
    ];

    static ProviderEvent[] Answer(string text, long prompt = 100) =>
        [new TextChunk(text), new CallFinished("stop", new ProviderUsage(prompt, 0, 10, null, null, null))];

    [Fact]
    public async Task Pruning_alone_gets_under_the_threshold_with_no_model_call()
    {
        using var h = Window(keepSteps: 2);
        h.Tools.Add(new FixedTool("big", 4000));
        h.Provider.Reply(Step("c1", "big", 1000)).Reply(Step("c2", "big", 2000)).Reply(Step("c3", "big", 3000)).Reply(Step("c4", "big", 6000))
            .Reply(Answer("done"));
        using var session = h.NewSession("long");
        var result = await session.RunAsync("work through it", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(5, h.Provider.Requests.Count); // four steps and the answer: no summary call
        Assert.Empty(h.Sink.Of<CompactionHappened>());
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.StartsWith("Pruned 2 old tool outputs"));

        var last = h.Provider.Requests[^1].Messages;
        var outputs = last.SelectMany(m => m.ToolCalls).Select(c => c.Output).ToList();
        Assert.Equal(4, outputs.Count);
        Assert.StartsWith("[output cleared to save context; full text in ", outputs[0]);
        Assert.StartsWith("[output cleared to save context; full text in ", outputs[1]);
        Assert.Equal(new string('x', 4000), outputs[2]);
        Assert.Equal(new string('x', 4000), outputs[3]);

        string path = outputs[0]["[output cleared to save context; full text in ".Length..^1];
        Assert.Equal(new string('x', 4000), File.ReadAllText(path));
        Assert.Contains(last.SelectMany(m => m.ToolCalls), c => c.CallId == "c1" && c.Tool == "big"); // the call itself stays

        var stored = h.Store.Messages(session.Id).SelectMany(m => m.ToolCalls).ToList();
        Assert.All(stored, c => Assert.Equal(new string('x', 4000), c.Output));
        Assert.Equal([true, true, false, false], stored.Select(c => c.Pruned));
        var exported = SessionExporter.Export(h.Store, session.Id)["messages"]!.AsArray().SelectMany(m => m!["parts"]!.AsArray())
            .Where(p => (string?)p!["type"] == "tool").Select(p => p!["pruned"]!.GetValue<bool>()).ToList();
        Assert.Equal([true, true, false, false], exported);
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
    public async Task Nothing_to_compact_is_only_said_when_even_pruning_and_summarising_free_nothing()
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
}
