using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>One event format for the live stream and for <c>kc read</c>.</summary>
public class EventFormatTests
{
    private static readonly string[] TranscriptTypes = ["user", "reasoning", "text", "tool_start", "tool_end", "compaction"];

    [Fact]
    public void Every_kind_of_event_serializes_with_type_first_and_ts_last_and_eventId_before_it()
    {
        var samples = Samples();
        Assert.Equal(Enum.GetValues<EventType>().Order(), samples.Select(s => s.Type).Order());
        var events = new EventBroadcaster(new RecordingSink());
        var stamped = new List<SessionEvent>();
        using var subscription = events.Subscribe(stamped.Add);
        foreach (var sample in samples)
        {
            events.Emit(sample);
        }

        foreach (var e in stamped)
        {
            var names = RunEventJson.ToJson(e).Select(p => p.Key).ToList();
            Assert.Equal(e.Type.Wire(), RunEventJson.ToJson(e)["type"]!.GetValue<string>());
            Assert.Equal(["type", "ts"], [names[0], names[^1]]);
            Assert.Equal("eventId", names[^2]);
        }

        Assert.Equal(["tool_start", "tool_end", "queued_sent"], [EventType.ToolStart.Wire(), EventType.ToolEnd.Wire(), EventType.QueuedSent.Wire()]);
    }

    [Fact]
    public void A_replayed_event_has_no_eventId_and_a_stored_event_names_its_message()
    {
        var json = RunEventJson.ToJson(new TextDelta("hi") { Stored = new StoredMessage("msg_1", 3, "build", "llama/local", null) });

        Assert.Equal(["type", "text", "messageId", "seq", "agent", "model", "ts"], json.Select(p => p.Key));
        Assert.Equal(3, json["seq"]!.GetValue<int>());
    }

    [Fact]
    public async Task EventId_counts_up_by_one_without_holes()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("done");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);

        await session.RunAsync("go", CancellationToken.None);

        var ids = h.Sink.Events.Select(e => e.EventId).ToList();
        Assert.True(ids.Count > 5);
        Assert.Equal(Enumerable.Range(1, ids.Count).Select(i => (long?)i), ids);
    }

    [Fact]
    public async Task A_turn_followed_live_and_the_same_turn_replayed_give_the_same_transcript()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        h.Provider
            .Reply(
                new ReasoningChunk("let me "),
                new ReasoningChunk("think"),
                new TextChunk("I will "),
                new TextChunk("echo."),
                new ToolCallBegun(0, "call-1", "echo"),
                new ToolCallArguments(0, """{"text":"hi"}"""),
                new CallFinished("tool_calls", new ProviderUsage(100, 10, 5, null, null, null)))
            .Text("all done");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        await session.RunAsync("please echo", CancellationToken.None);

        var live = Transcript(h.Sink.Events);
        var control = new SessionControl(h.Paths, h.Store);
        var replayed = Transcript(control.Replay(session.Id, null));

        Assert.Equal(["user", "reasoning", "text", "tool_start", "tool_end", "text"], live.Select(e => (string)e["type"]!));
        Assert.Equal(live.Select(e => e.ToJsonString()), replayed.Select(e => e.ToJsonString()));
        Assert.Equal("let me think", (string)live[1]["text"]!);
        Assert.All(replayed, e => Assert.NotNull(e["messageId"]));
    }

    [Fact]
    public async Task A_replay_starts_with_the_session_line_and_last_N_counts_messages()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        var control = new SessionControl(h.Paths, h.Store);

        var all = control.Replay(session.Id, null);
        var last = control.Replay(session.Id, 2);

        Assert.IsType<SessionStarted>(all[0]);
        Assert.Equal(session.Id, ((SessionStarted)all[0]).Id);
        Assert.Equal(["user", "text", "user", "text"], all.Skip(1).Select(e => e.Type.Wire()));
        Assert.Equal(["second", "two"], last.Skip(1).Select(e => e is UserMessage u ? u.Text : ((TextDelta)e).Text));
    }

    [Fact]
    public async Task A_compaction_replays_with_its_summary_and_keepFromSeq()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two").Text("THE SUMMARY");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);
        Assert.True(await session.CompactAsync("manual", CancellationToken.None));
        var control = new SessionControl(h.Paths, h.Store);

        var live = Assert.Single(h.Sink.Of<CompactionHappened>());
        var replayed = Assert.Single(control.Replay(session.Id, null).OfType<CompactionHappened>());

        Assert.Equal("THE SUMMARY", replayed.Summary);
        Assert.Equal((live.Summary, live.KeepFromSeq, live.PromptSeq, live.Stored), (replayed.Summary, replayed.KeepFromSeq, replayed.PromptSeq, replayed.Stored));
        var json = RunEventJson.ToJson(replayed);
        Assert.Equal(replayed.KeepFromSeq, json["keepFromSeq"]!.GetValue<int>());
        Assert.Equal("THE SUMMARY", json["summary"]!.GetValue<string>());
    }

    [Fact]
    public void The_session_and_done_lines_still_match_the_patterns_the_scripts_read_them_with()
    {
        var session = RunEventJson.ToJson(new SessionStarted("ses_01abc", "build", "llama/local", false)).ToJsonString();
        var done = RunEventJson.ToJson(new RunDone("stop", 0, new RunTotals(1, 0, 1, 0, 1, null, 5))).ToJsonString();
        var stamped = new EventBroadcaster(new RecordingSink());
        var heard = new List<SessionEvent>();
        using var subscription = stamped.Subscribe(heard.Add);
        stamped.Emit(new RunDone("stop", 0, new RunTotals(1, 0, 1, 0, 1, null, 5)));
        string live = RunEventJson.ToJson(heard.Single()).ToJsonString();

        const string SessionPattern = "\"type\"\\s*:\\s*\"session\"\\s*,\\s*\"id\"\\s*:\\s*\"(ses_[^\"]+)\"";
        const string DonePattern = "\"type\"\\s*:\\s*\"done\"\\s*,\\s*\"finish\"\\s*:\\s*\"?([^\",]*)\"?\\s*,\\s*\"exit\"\\s*:\\s*(\\d+)";
        Assert.Equal("ses_01abc", Regex.Match(session, SessionPattern).Groups[1].Value);
        Assert.Equal(["stop", "0"], [Regex.Match(done, DonePattern).Groups[1].Value, Regex.Match(done, DonePattern).Groups[2].Value]);
        Assert.Equal(["stop", "0"], [Regex.Match(live, DonePattern).Groups[1].Value, Regex.Match(live, DonePattern).Groups[2].Value]);
        Assert.Matches("\"type\":\"session\",\"id\":\"ses_[^\"]*", session);
    }

    /// <summary>The events that make up the chat log, text and reasoning pieces joined, with what differs between a live and a replayed event left out.</summary>
    private static List<JsonObject> Transcript(IEnumerable<SessionEvent> events)
    {
        var lines = new List<JsonObject>();
        foreach (var e in events)
        {
            var json = RunEventJson.ToJson(e);
            string type = json["type"]!.GetValue<string>();
            if (!TranscriptTypes.Contains(type))
            {
                continue;
            }

            json.Remove("ts");
            json.Remove("eventId");
            if (lines.Count > 0 && (type is "text" or "reasoning") && lines[^1]["type"]!.GetValue<string>() == type && lines[^1]["messageId"]!.GetValue<string>() == json["messageId"]!.GetValue<string>())
            {
                lines[^1]["text"] = lines[^1]["text"]!.GetValue<string>() + json["text"]!.GetValue<string>();
                continue;
            }

            lines.Add(json);
        }

        return lines;
    }

    private static List<SessionEvent> Samples()
    {
        var stored = new StoredMessage("msg_1", 1, "build", "llama/local", null);
        var usage = new UsageRecord
        {
            SessionId = "ses_1", Model = new ModelRef("llama/local", "llama", "local"), AgentHash = "h", Finish = "stop", Timings = "{\"predicted_per_second\":42}",
        };
        return
        [
            new SessionStarted("ses_1", "build", "llama/local", false),
            new UserMessage("hi", [new ToolImage("a.png", "image/png", 1, 2, 3)], false, null) { Stored = stored },
            new ReasoningDelta("r") { Stored = stored },
            new TextDelta("t") { Stored = stored },
            new ToolStarted("c1", "echo", JsonDocument.Parse("{}").RootElement) { Stored = stored },
            new ToolFinished("c1", "echo", "ok", "out", false, 1) { Stored = stored },
            new QueuedMessageSent("q"),
            new UsageReported(usage),
            new CompactionHappened("manual", "summary", 3, null) { Stored = stored },
            new LimitHit("maxSteps"),
            new RunError("bad", false),
            new SubAgentProgress("c1", 1, 1, false),
            new Notice("n"),
            new ReviewStarted("review_1", "the tests pass"),
            new RunDone("stop", 0, new RunTotals(1, 0, 1, 0, 1, null, 5)),
            new CommandRan("undo", string.Empty, "Undid the last turn.", 2),
            new StateChanged(new SessionStatus("ses_1", "C:/work", "title", "build", "llama/local", null, true, 1, "idle", 0, null, 0, 0, null, 0, DateTimeOffset.UtcNow)),
            new PendingOpened(new PendingInfo("p1", PendingInfo.Permission, new JsonObject(), DateTimeOffset.UtcNow)),
            new PendingAnswered("p1"),
            new SessionClosed(),
            new SessionReset(),
        ];
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }
}
