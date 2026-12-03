using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Commands;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>Following a session to the end of a turn, catching up from a message, and reading what the model sees.</summary>
public class FollowTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static CancellationToken Timeout => new CancellationTokenSource(Patience).Token;

    // ---- --until-done
    [Fact]
    public async Task Until_done_on_an_idle_session_returns_at_once_with_nothing_on_the_stream()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);

        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(UntilDone: true), onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("finished", ExitCode.Ok), (outcome!.Outcome, outcome.ExitCode));
        Assert.Empty(heard.Events);
    }

    [Fact]
    public async Task Until_done_on_a_running_session_ends_with_done_and_the_exit_code_of_the_turn()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("the end");
        using var live = new LiveSession(h);
        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(UntilDone: true), onLine, Timeout));
        await heard.AttachedAsync(live);
        gate.Release.SetResult();
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("finished", ExitCode.Ok, "the end"), (outcome!.Outcome, outcome.ExitCode, outcome.Answer));
        Assert.Equal("done", heard.Types[^1]);
    }

    [Fact]
    public async Task Until_done_on_a_turn_that_fails_gives_the_exit_code_of_the_failure()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Fail(new KitsuneCode.Core.Providers.ProviderException(KitsuneCode.Core.Providers.ProviderErrorKind.Auth, "offline"));
        using var live = new LiveSession(h);
        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(UntilDone: true), onLine, Timeout));
        await heard.AttachedAsync(live);
        gate.Release.SetResult();
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("finished", ExitCode.Failure), (outcome!.Outcome, outcome.ExitCode));
    }

    [Fact]
    public async Task Until_done_on_a_session_waiting_for_input_ends_with_exit_4()
    {
        using var h = new SessionHarness();
        var pending = new PendingInput();
        var prompt = pending.WrapPermission(null);
        h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
        h.Provider.ToolCall("ask", "{}").Text("done");
        using var live = new LiveSession(h, pending);
        live.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => live.Control.PendingAsync(live.Id, Timeout).Result.Count == 1, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(UntilDone: true), onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("pending", ExitCode.InputPending), (outcome!.Outcome, outcome.ExitCode));
        Assert.Single(outcome.Pending);
        await live.Control.AnswerAsync(live.Id, outcome.Pending[0].Id, PendingAnswers.Permission("allow"), Timeout);
        await live.FinishRunAsync();
    }

    [Fact]
    public async Task Answer_with_events_gives_the_rest_of_the_turn_from_the_answered_event_to_done()
    {
        using var h = new SessionHarness();
        var pending = new PendingInput();
        h.Tools.Add(AskingTool(pending));
        h.Provider.ToolCall("ask", "{}").Text("carried on");
        using var live = new LiveSession(h, pending);
        live.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => live.Control.PendingAsync(live.Id, Timeout).Result.Count == 1, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.AnswerAndFollowAsync(live.Id, "p1", PendingAnswers.Permission("allow"), null, onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("finished", ExitCode.Ok, "carried on"), (outcome!.Outcome, outcome.ExitCode, outcome.Answer));
        Assert.Equal("answered", heard.Types[0]);
        Assert.Contains("tool_end", heard.Types);
        Assert.Equal("done", heard.Types[^1]);
    }

    [Fact]
    public async Task Answer_with_events_ends_with_exit_4_on_the_next_prompt_and_not_on_the_one_it_answered()
    {
        using var h = new SessionHarness();
        var pending = new PendingInput();
        h.Tools.Add(AskingTool(pending));
        h.Provider.ToolCall("ask", "{}").ToolCall("ask", "{}").Text("done");
        using var live = new LiveSession(h, pending);
        live.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => live.Control.PendingAsync(live.Id, Timeout).Result.Count == 1, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.AnswerAndFollowAsync(live.Id, "p1", PendingAnswers.Permission("allow"), null, onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("pending", ExitCode.InputPending), (outcome!.Outcome, outcome.ExitCode));
        Assert.Equal("p2", Assert.Single(outcome.Pending).Id);
        Assert.Contains("pending", heard.Types);
        await live.Control.AnswerAsync(live.Id, "p2", PendingAnswers.Permission("allow"), Timeout);
        await live.FinishRunAsync();
    }

    [Fact]
    public async Task Answer_with_events_for_something_that_is_not_pending_is_refused_before_any_event()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h, new PendingInput());

        var heard = Heard.Start(onLine => live.Control.AnswerAndFollowAsync(live.Id, "p9", PendingAnswers.Permission("allow"), null, onLine, Timeout));
        var refusal = await Assert.ThrowsAsync<SessionException>(() => heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken));

        Assert.Contains("p9", refusal.Message);
        Assert.Empty(heard.Events);
    }

    [Fact]
    public async Task Until_done_ends_with_exit_5_when_the_timeout_runs_out()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        using var live = new LiveSession(h);
        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(UntilDone: true, Timeout: TimeSpan.FromMilliseconds(300)), onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("timeout", ExitCode.Timeout), (outcome!.Outcome, outcome.ExitCode));
        gate.Release.SetResult();
        await live.FinishRunAsync();
    }

    // ---- --events on a command
    [Fact]
    public async Task Send_with_events_gives_the_turn_from_the_user_message_to_done_with_no_event_missing()
    {
        using var h = new SessionHarness();
        h.Provider.Text("hello");
        using var live = new LiveSession(h);
        long before = h.Sink.Events.LastOrDefault()?.EventId ?? 0;

        var heard = Heard.Start(onLine => live.Control.SendAndFollowAsync(live.Id, "go", null, onLine, Timeout));
        var outcome = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(("finished", ExitCode.Ok), (outcome!.Outcome, outcome.ExitCode));
        var ids = heard.Events.Select(e => e["eventId"]!.GetValue<long>()).ToList();
        Assert.Equal(Enumerable.Range((int)before + 1, ids.Count).Select(i => (long)i), ids);
        Assert.Equal("done", heard.Types[^1]);
        var user = heard.Events.Single(e => (string?)e["type"] == "user");
        Assert.Equal("go", (string?)user["text"]);
        Assert.Contains(heard.Events, e => (string?)e["type"] == "text" && (string?)e["text"] == "hello");
    }

    [Fact]
    public async Task Send_with_events_that_is_refused_ends_in_an_error_before_any_event()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        var lines = new List<string>();

        Func<string, Task> collect = line =>
        {
            lines.Add(line);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<SessionException>(() => live.Control.SendAndFollowAsync(live.Id, " ", null, collect, Timeout));

        Assert.Empty(lines);
    }

    [Fact]
    public async Task Command_compact_with_wait_returns_compacted_and_with_events_follows_the_compaction()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two").Text("THE SUMMARY").Text("three").Text("FOUR SUMMARY");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        await live.RunAsync("second");

        var waited = await live.Control.CommandAndWaitAsync(live.Id, "compact", string.Empty, null, Timeout);

        Assert.Equal(("finished", "compacted", ExitCode.Ok), (waited.Outcome, waited.Done!["finish"]!.GetValue<string>(), waited.ExitCode));
        Assert.Null(waited.Answer);
        await live.RunAsync("third");

        var heard = Heard.Start(onLine => live.Control.CommandAndFollowAsync(live.Id, "compact", string.Empty, null, onLine, Timeout));
        var followed = await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal("compacted", followed!.Done!["finish"]!.GetValue<string>());
        Assert.Contains("compaction", heard.Types);
        Assert.Equal("done", heard.Types[^1]);
    }

    [Fact]
    public async Task A_cancel_then_compact_with_wait_then_continue_with_wait_finishes_the_interrupted_turn()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Hang().Text("THE SUMMARY").Text("carried on");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        live.Controller.Execute(new SendMessage("second"));
        await Wait.UntilAsync(() => h.Sink.Of<TextDelta>().Any(d => d.Text == "working"), TestContext.Current.CancellationToken);
        await live.Control.CancelAsync(live.Id, Timeout);
        await live.FinishRunAsync();

        var compacted = await live.Control.CommandAndWaitAsync(live.Id, "compact", string.Empty, null, Timeout);
        Assert.Equal("compacted", compacted.Done!["finish"]!.GetValue<string>());
        var carried = await live.Control.CommandAndWaitAsync(live.Id, "continue", string.Empty, null, Timeout);

        Assert.Equal(("finished", "carried on", ExitCode.Ok), (carried.Outcome, carried.Answer, carried.ExitCode));
        Assert.Equal("stop", carried.Done!["finish"]!.GetValue<string>());
    }

    [Fact]
    public async Task Wait_and_events_on_a_command_that_starts_no_run_are_refused_and_the_command_is_not_carried_out()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);

        var waited = await Assert.ThrowsAsync<SessionException>(() => live.Control.CommandAndWaitAsync(live.Id, "title", "Changed", null, Timeout));
        var followed = await Assert.ThrowsAsync<SessionException>(() => live.Control.CommandAndFollowAsync(live.Id, "title", "Changed", null, _ => Task.CompletedTask, Timeout));
        var unknown = await Assert.ThrowsAsync<SessionException>(() => live.Control.CommandAndWaitAsync(live.Id, "no-such-skill", string.Empty, null, Timeout));

        Assert.Contains("does not start a run", waited.Message);
        Assert.Contains("does not start a run", followed.Message);
        Assert.Contains("does not start a run", unknown.Message);
        Assert.NotEqual("Changed", live.Session.Info.Title);
    }

    [Fact]
    public async Task The_options_that_do_not_go_together_are_usage_errors_before_the_session_is_asked()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        string id = live.Id;

        string[][] misuse =
        [
            ["send", id, "x", "--events", "--wait"],
            ["send", id, "x", "--events", "--quiet"],
            ["send", id, "x", "--timeout", "5s"],
            ["command", id, "title", "X", "--wait"],
            ["command", id, "undo", "--events"],
            ["command", id, "compact", "--events", "--wait"],
            ["answer", id, "p1", "allow", "--wait"],
            ["answer", id, "p1", "allow", "--timeout", "5s"],
            ["events", id, "--timeout", "5s"],
            ["events", id, "--last", "3"],
            ["read", id, "--context", "--last", "3"],
            ["read", id, "--context", "--from", "msg_1"],
        ];
        foreach (var args in misuse)
        {
            Assert.Equal(ExitCode.Usage, await ControlCommands.RunAsync(h.Paths, args));
        }

        Assert.NotEqual("X", live.Session.Info.Title);
    }

    [Fact]
    public void Parse_takes_events_until_done_from_and_context()
    {
        var parsed = ControlCommands.Parse(["events", "ses_1", "--from", "msg_1", "--last", "3", "--until-done", "--timeout", "5s"]);
        var read = ControlCommands.Parse(["read", "ses_1", "--context"]);
        var send = ControlCommands.Parse(["send", "ses_1", "go", "--events"]);

        Assert.Equal(("msg_1", 3, true, TimeSpan.FromSeconds(5)), (parsed.From, parsed.Last, parsed.UntilDone, parsed.Timeout));
        Assert.True(read.Context);
        Assert.True(send.Events);
    }

    // ---- --from and --last
    [Fact]
    public async Task From_an_existing_message_gives_exactly_what_came_after_it_in_a_read_and_on_the_stream()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        await live.RunAsync("second");
        string from = h.Store.Messages(live.Id)[1].Id;

        var read = live.Control.ReplaySince(live.Id, from, null);
        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: from), onLine, Timeout));
        await heard.AttachedAsync(live);

        Assert.Equal(["user", "text"], read.Select(e => e.Type.Wire()));
        Assert.Equal(["second", "two"], read.Select(e => e is UserMessage u ? u.Text : ((TextDelta)e).Text));
        Assert.Equal(["user", "text"], heard.Types);
        Assert.Equal(["second", "two"], heard.Events.Select(e => (string?)e["text"]));
        Assert.All(heard.Events, e => Assert.Null(e["eventId"]));
        live.Server.Dispose();
        Assert.Null(await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task From_the_last_message_gives_nothing_and_the_stream_goes_on_from_there()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        string from = h.Store.Messages(live.Id)[^1].Id;

        Assert.Empty(live.Control.ReplaySince(live.Id, from, null));
        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: from), onLine, Timeout));
        await heard.AttachedAsync(live);
        await live.RunAsync("second");
        live.Server.Dispose();
        await heard.Outcome.WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal("user", heard.Types.First(t => t != "state"));
        Assert.Contains(heard.Events, e => (string?)e["type"] == "text" && (string?)e["text"] == "two");
        Assert.DoesNotContain(heard.Events, e => (string?)e["type"] == "reset");
    }

    [Fact]
    public async Task From_a_message_that_an_undo_or_a_clear_removed_gives_reset_first()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        await live.RunAsync("second");
        string removed = h.Store.Messages(live.Id)[2].Id;
        await live.Control.CommandAsync(live.Id, "undo", string.Empty, Timeout);

        var read = live.Control.ReplaySince(live.Id, removed, null);
        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: removed), onLine, Timeout));
        await heard.AttachedAsync(live);

        Assert.Equal(["reset", "user", "text"], read.Select(e => e.Type.Wire()));
        Assert.Null(read[0].EventId);
        Assert.Equal(["reset", "user", "text"], heard.Types);
        Assert.Equal(["first", "one"], heard.Events.Skip(1).Select(e => (string?)e["text"]));

        await live.Control.CommandAsync(live.Id, "clear", string.Empty, Timeout);
        Assert.Equal(["reset"], live.Control.ReplaySince(live.Id, removed, null).Select(e => e.Type.Wire()));
        var afterClear = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: removed), onLine, Timeout));
        await afterClear.AttachedAsync(live);
        Assert.Equal(["reset"], afterClear.Types);
        live.Server.Dispose();
    }

    [Fact]
    public async Task From_with_more_than_last_messages_after_it_gives_reset_then_the_last_ones()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two").Text("three");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        await live.RunAsync("second");
        await live.RunAsync("third");
        var stored = h.Store.Messages(live.Id);

        var cut = live.Control.ReplaySince(live.Id, stored[0].Id, 2);
        var fits = live.Control.ReplaySince(live.Id, stored[3].Id, 2);
        var heard = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: stored[0].Id, Last: 2), onLine, Timeout));
        await heard.AttachedAsync(live);

        Assert.Equal(["reset", "user", "text"], cut.Select(e => e.Type.Wire()));
        Assert.Equal(["third", "three"], cut.Skip(1).Select(e => e is UserMessage u ? u.Text : ((TextDelta)e).Text));
        Assert.Equal(["user", "text"], fits.Select(e => e.Type.Wire()));
        Assert.Equal(["reset", "user", "text"], heard.Types);
        live.Server.Dispose();
    }

    [Fact]
    public async Task A_follower_that_connects_in_the_middle_of_a_reply_ends_up_with_the_same_text_as_one_that_followed_from_the_start()
    {
        using var h = new SessionHarness();
        var gate = new TaskCompletionSource();
        h.Provider.Text("one").Paused("first part, ", gate.Task, "second part");
        using var live = new LiveSession(h);
        await live.RunAsync("a");
        string from = h.Store.Messages(live.Id)[^1].Id;
        var whole = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(), onLine, Timeout));
        await whole.AttachedAsync(live);
        live.Controller.Execute(new SendMessage("b"));
        await Wait.UntilAsync(() => whole.Events.Any(e => (string?)e["text"] == "first part, "), TestContext.Current.CancellationToken);

        var late = Heard.Start(onLine => live.Control.FollowAsync(live.Id, new FollowOptions(From: from), onLine, Timeout));
        await late.AttachedAsync(live);
        gate.SetResult();
        await live.FinishRunAsync();
        live.Server.Dispose();
        await Task.WhenAll(whole.Outcome, late.Outcome).WaitAsync(Patience, TestContext.Current.CancellationToken);

        string reply = live.Session.Messages.Last(m => m.Role == Role.Assistant).Id;
        Assert.Equal("first part, second part", whole.TextOf(reply));
        Assert.Equal("first part, second part", late.TextOf(reply));
        Assert.Single(late.Events, e => (string?)e["type"] == "user" && (string?)e["text"] == "b");
    }

    // ---- --context
    [Fact]
    public async Task Context_after_a_compaction_starts_with_the_summary_and_continues_from_keepFromSeq_and_equals_the_context_of_the_open_session()
    {
        using var h = TinyWindow();
        h.Provider.Reply(Reply("one", 100)).Reply(Reply("two", 600)).Reply(Reply("SUMMARY OF ONE AND TWO", 700)).Reply(Reply("three", 200));
        using var live = new LiveSession(h, agent: "small");
        await live.RunAsync("first");
        await live.RunAsync("second");
        await live.RunAsync("third");
        var compaction = h.Store.Messages(live.Id).SelectMany(m => m.Parts.OfType<CompactionPart>()).Single();

        var events = live.Control.ReplayContext(live.Id);

        Assert.Equal(["session", "compaction", "user", "text"], events.Select(e => e.Type.Wire()));
        var summary = Assert.IsType<CompactionHappened>(events[1]);
        Assert.Equal(("SUMMARY OF ONE AND TWO", compaction.KeepFromSeq), (summary.Summary, summary.KeepFromSeq));
        var open = live.Session.Context();
        Assert.Contains("SUMMARY OF ONE AND TWO", open[0].Text);
        Assert.Equal(open.Skip(1).Select(m => m.Seq), events.OfType<StoredEvent>().Skip(1).Select(e => e.Stored!.Seq));
        Assert.All(events.OfType<StoredEvent>().Skip(1), e => Assert.True(e.Stored!.Seq >= compaction.KeepFromSeq));
        Assert.Equal(open.Skip(1).Select(m => m.Text), events.Skip(2).Select(e => e is UserMessage u ? u.Text : ((TextDelta)e).Text));
    }

    [Fact]
    public async Task Context_of_a_session_with_no_compaction_is_the_whole_session_and_works_without_the_session_being_open()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        string id;
        using (var live = new LiveSession(h))
        {
            await live.RunAsync("first");
            await live.RunAsync("second");
            id = live.Id;
        }

        var control = new SessionControl(h.Paths, h.Store);
        var context = control.ReplayContext(id);

        Assert.Equal(["session", "user", "text", "user", "text"], context.Select(e => e.Type.Wire()));
        Assert.Equal(control.Replay(id, null).Select(e => e.Type.Wire()), context.Select(e => e.Type.Wire()));
    }

    private static SessionHarness TinyWindow() => new(paths =>
    {
        File.WriteAllText(Path.Combine(paths.ProvidersDir, "llama.json"), File.ReadAllText(Path.Combine(paths.ProvidersDir, "llama.json")).Replace("\"contextWindow\": 131072", "\"contextWindow\": 1000"));
        File.WriteAllText(Path.Combine(paths.AgentsDir, "small.json"), """
            { "name": "small", "systemPrompt": "sys", "environment": false, "compaction": { "at": 0.5, "keepTurns": 1 } }
            """);
    });

    private static KitsuneCode.Core.Providers.ProviderEvent[] Reply(string text, long prompt) =>
        [new KitsuneCode.Core.Providers.TextChunk(text), new KitsuneCode.Core.Providers.CallFinished("stop", new KitsuneCode.Core.Providers.ProviderUsage(prompt, 0, 10, null, null, null))];

    /// <summary>A follow running in the background: the event lines it has heard, and its outcome once it ends.</summary>
    /// <summary>A tool that asks for permission through <paramref name="pending"/> each time it is called.</summary>
    private static AskTool AskingTool(PendingInput pending)
    {
        var prompt = pending.WrapPermission(null);
        var request = new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool");
        return new AskTool(ct => prompt.AskAsync(request, ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default));
    }

    private sealed class Heard
    {
        private readonly ConcurrentQueue<string> _lines = new();

        private Heard()
        {
        }

        public Task<WaitOutcome?> Outcome { get; private set; } = null!;

        /// <summary>The event lines heard so far, without the pings <see cref="AttachedAsync"/> sends.</summary>
        public IReadOnlyList<JsonObject> Events => [.. _lines.Select(l => JsonNode.Parse(l)!.AsObject()).Where(e => (string?)e["type"] != "notice")];

        public IReadOnlyList<string> Types => [.. Events.Select(e => (string)e["type"]!)];

        public static Heard Start(Func<Func<string, Task>, Task<WaitOutcome?>> follow)
        {
            var heard = new Heard();
            heard.Outcome = Task.Run(() => follow(line =>
            {
                heard._lines.Enqueue(line);
                return Task.CompletedTask;
            }));
            return heard;
        }

        /// <summary>Emits a notice until the follower has heard one: it is attached, and what it was handed on connecting has arrived.</summary>
        public async Task AttachedAsync(LiveSession live)
        {
            for (int i = 0; i < 200 && !_lines.Any(l => l.Contains("\"type\":\"notice\"")); i++)
            {
                live.Events.Emit(new Notice("ping"));
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            Assert.Contains(_lines, l => l.Contains("\"type\":\"notice\""));
        }

        public string TextOf(string messageId) =>
            string.Concat(Events.Where(e => (string?)e["type"] == "text" && (string?)e["messageId"] == messageId).Select(e => (string)e["text"]!));
    }
}
