using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>The events only a live session has: commands, state, pending input and the end of the stream.</summary>
public class LiveEventTests
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token;

    [Fact]
    public async Task Undo_and_clear_over_the_pipe_each_give_one_command_event_with_lastSeq_and_leave_nothing_in_a_replay()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        using var live = new LiveSession(h);
        await live.RunAsync("first");
        await live.RunAsync("second");

        await live.Control.CommandAsync(live.Id, "undo", string.Empty, Timeout);
        var undo = Assert.Single(h.Sink.Of<CommandRan>());
        Assert.Equal(("undo", string.Empty, 2), (undo.Name, undo.Argument, undo.LastSeq));
        Assert.Equal(2, live.Control.Replay(live.Id, null).OfType<UserMessage>().Count() + live.Control.Replay(live.Id, null).OfType<TextDelta>().Count());

        await live.Control.CommandAsync(live.Id, "clear", string.Empty, Timeout);
        var commands = h.Sink.Of<CommandRan>().ToList();
        Assert.Equal(["undo", "clear"], commands.Select(c => c.Name));
        Assert.Equal(0, commands[1].LastSeq);
        Assert.Single(live.Control.Replay(live.Id, null));
        Assert.DoesNotContain(live.Control.Replay(live.Id, null), e => e is CommandRan);
        Assert.Equal(commands.Select(c => c.Result), commands.Select(c => RunEventJson.ToJson(c)["result"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_commands_of_a_slash_command_are_the_same_methods_and_give_the_same_events()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        await session.RunAsync("first", CancellationToken.None);
        var commands = new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(ControlTarget.Started), null);

        commands.Title("A name");
        commands.Undo();
        commands.Clear();

        var ran = h.Sink.Of<CommandRan>().ToList();
        Assert.Equal([("title", "A name", 2), ("undo", string.Empty, 0), ("clear", string.Empty, 0)], ran.Select(c => (c.Name, c.Argument, c.LastSeq)));
    }

    [Fact]
    public async Task Changing_agent_model_effort_and_title_each_give_a_state_event_equal_to_the_status_reply()
    {
        using var h = new SessionHarness(paths => SessionHarness.AddModel(paths, "other", """{ "id": "other", "contextWindow": 8000, "maxOutputTokens": 1000, "reasoningLevels": ["low", "high"] }"""));
        using var live = new LiveSession(h);

        foreach (var (what, value) in new[] { ("agent", "plan"), ("model", "llama/other"), ("effort", "high") })
        {
            int before = h.Sink.Of<StateChanged>().Count();
            await live.Control.SwitchAsync(live.Id, what, value, Timeout);
            await AssertLastStateEqualsStatusAsync(h, live, before);
        }

        int titles = h.Sink.Of<StateChanged>().Count();
        await live.Control.CommandAsync(live.Id, "title", "Renamed", Timeout);
        await AssertLastStateEqualsStatusAsync(h, live, titles);
        Assert.Equal("Renamed", h.Sink.Of<StateChanged>().Last().Status.Title);
    }

    [Fact]
    public async Task A_turn_gives_state_running_then_done_then_state_idle()
    {
        using var h = new SessionHarness();
        h.Provider.Text("hello");
        using var live = new LiveSession(h);

        await live.RunAsync("go");

        // The title the prompt gives is a change of its own, so there may be more than one state event while it runs.
        var kinds = h.Sink.Events
            .Select(e => e switch { StateChanged s => "state " + s.Status.State, RunDone => "done", _ => null })
            .Where(k => k is not null)
            .ToList();
        int done = kinds.IndexOf("done");
        Assert.Equal("state running", kinds[0]);
        Assert.All(kinds.Take(done), k => Assert.Equal("state running", k));
        Assert.Equal(["done", "state idle"], kinds.Skip(done));
    }

    [Fact]
    public async Task A_permission_prompt_gives_pending_and_its_answer_gives_answered()
    {
        using var h = new SessionHarness();
        var pending = new PendingInput();
        var prompt = pending.WrapPermission(null);
        h.Tools.Add(new AskTool(ct => prompt.AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
        h.Provider.ToolCall("ask", "{}").Text("done");
        using var live = new LiveSession(h, pending);
        live.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => live.Control.PendingAsync(live.Id, Timeout).Result.Count == 1, Timeout);

        var open = Assert.Single(await live.Control.PendingAsync(live.Id, Timeout));
        var opened = Assert.Single(h.Sink.Of<PendingOpened>());
        Assert.Equal((open.Id, open.Kind), (opened.Info.Id, opened.Info.Kind));
        Assert.Equal(PendingInput.WaitingForPermission, h.Sink.Of<StateChanged>().Last().Status.State);

        await live.Control.AnswerAsync(live.Id, open.Id, PendingAnswers.Permission("allow"), Timeout);
        await live.FinishRunAsync();

        Assert.Equal(open.Id, Assert.Single(h.Sink.Of<PendingAnswered>()).Id);
        var order = h.Sink.Events.Where(e => e is PendingOpened or PendingAnswered).Select(e => e.Type.Wire());
        Assert.Equal(["pending", "answered"], order);
    }

    [Fact]
    public async Task A_follower_of_a_session_that_ends_gets_closed_as_its_last_line()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        var heard = await FollowAsync(live.Control, live.Id, live.Events);

        live.Server.Dispose();

        var lines = await heard.FinishAsync();
        Assert.Equal("closed", JsonNode.Parse(lines[^1])!["type"]!.GetValue<string>());
        Assert.Equal(1, lines.Count(l => l.Contains("\"type\":\"closed\"")));
    }

    [Fact]
    public async Task A_follower_of_a_window_session_that_is_replaced_gets_closed_as_its_last_line()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var host = new SessionHost(h.Services(), events);
        host.EnableControl(_ => ControlTarget.ForController(host.Controller!), events);
        var first = host.OpenNew(h.Folder);
        var control = new SessionControl(h.Paths, h.Store);
        var heard = await FollowAsync(control, first.Id, events);

        var second = host.OpenNew(h.Folder);

        var lines = await heard.FinishAsync();
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("closed", JsonNode.Parse(lines[^1])!["type"]!.GetValue<string>());
    }

    private static async Task AssertLastStateEqualsStatusAsync(SessionHarness h, LiveSession live, int statesBefore)
    {
        var states = h.Sink.Of<StateChanged>().ToList();
        Assert.True(states.Count > statesBefore, "a state event");
        var status = await live.Control.StatusAsync(live.Id, Timeout);
        Assert.Equal(status.ToJson().ToJsonString(), states[^1].Status.ToJson().ToJsonString());
    }

    /// <summary>Follows a session's events; a marker is emitted until the follower has heard one, so it is attached when this returns.</summary>
    private static async Task<Follower> FollowAsync(SessionControl control, string id, EventBroadcaster events)
    {
        var heard = new ConcurrentQueue<string>();
        var task = Task.Run(
            () => control.FollowAsync(
                id,
                new FollowOptions(),
                line =>
                {
                    heard.Enqueue(line);
                    return Task.CompletedTask;
                },
                Timeout),
            TestContext.Current.CancellationToken);
        for (int i = 0; i < 200 && heard.IsEmpty; i++)
        {
            events.Emit(new Notice("ping"));
            await Task.Delay(25, Timeout);
        }

        Assert.False(heard.IsEmpty);
        return new Follower(task, heard);
    }

    private sealed record Follower(Task Task, ConcurrentQueue<string> Heard)
    {
        public async Task<List<string>> FinishAsync()
        {
            await Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return [.. Heard];
        }
    }
}
