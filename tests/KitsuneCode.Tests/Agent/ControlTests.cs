using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A tool that holds the run until the test lets it go, so a session can be observed mid-run.</summary>
sealed class GateTool : ITool
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Name => "gate";
    public string Description => "Waits for the test.";
    public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new ToolResult("released");
    }
}

/// <summary>The session-control API and the control pipe, against an in-process session on a scripted model.</summary>
public class ControlTests
{
    /// <summary>A live session with its control pipe open, the way the full-screen view runs one.</summary>
    sealed class LiveSession : IDisposable
    {
        public SessionControl Control { get; }
        public AgentSession Session { get; }
        public SessionController Controller { get; }
        public ControlServer Server { get; }
        public EventBroadcaster Events { get; }

        public LiveSession(SessionHarness h)
        {
            Events = new EventBroadcaster(h.Sink);
            Session = AgentSession.Create(h.Services(), Events, h.Folder, null, null);
            Controller = new SessionController(Session);
            Server = new ControlServer(Session.Id, ControlTarget.ForController(Controller), Events);
            Control = new SessionControl(h.Paths, h.Store);
        }

        public string Id => Session.Id;

        public async Task FinishRunAsync()
        {
            if (Controller.CurrentRun is { } run) await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        public void Dispose()
        {
            Server.Dispose();
            Session.Dispose();
        }
    }

    static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token;

    [Fact]
    public async Task Status_over_the_pipe_reports_the_idle_session_and_a_running_one()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        using var live = new LiveSession(h);

        var idle = await live.Control.StatusAsync(live.Id, Timeout);
        Assert.Equal((true, SessionStatus.Idle, Environment.ProcessId), (idle.Live, idle.State, idle.Pid));
        Assert.Equal(("build", "llama/local"), (idle.Agent, idle.Model));
        Assert.Equal(h.Folder, idle.Folder);

        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Timeout);
        var running = await live.Control.StatusAsync(live.Id, Timeout);
        Assert.Equal(SessionStatus.Running, running.State);

        gate.Release.SetResult();
        await live.FinishRunAsync();
    }

    [Fact]
    public async Task Send_to_an_idle_session_starts_a_turn()
    {
        using var h = new SessionHarness();
        h.Provider.Text("hello back");
        using var live = new LiveSession(h);

        string result = await live.Control.SendAsync(live.Id, "hello", Timeout);
        Assert.Equal(ControlTarget.Started, result);
        await live.FinishRunAsync();
        Assert.Equal(["hello"], h.Store.Messages(live.Id).Where(m => m.Role == Role.User).Select(m => m.Text));
    }

    [Fact]
    public async Task Send_to_a_running_session_is_steering_picked_up_after_the_tool_results()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        using var live = new LiveSession(h);
        live.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Timeout);

        Assert.Equal(ControlTarget.Queued, await live.Control.SendAsync(live.Id, "also list the files", Timeout));
        Assert.Equal(1, (await live.Control.StatusAsync(live.Id, Timeout)).Queued);
        gate.Release.SetResult();
        await live.FinishRunAsync();

        var second = h.Provider.Requests[1].Messages;
        Assert.Equal([Role.User, Role.Assistant, Role.User], second.Select(m => m.Role));
        Assert.Equal("also list the files", second[2].Text);
    }

    [Fact]
    public async Task Cancel_ends_the_run_like_Esc_Esc_and_an_idle_session_has_nothing_to_cancel()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        using var live = new LiveSession(h);
        Assert.Equal(ControlTarget.NothingRunning, await live.Control.CancelAsync(live.Id, Timeout));

        live.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => !(h.Provider.Requests.Count == 0), Timeout);
        Assert.Equal(ControlTarget.Cancelled, await live.Control.CancelAsync(live.Id, Timeout));
        var result = await live.Controller.CurrentRun!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((ExitCode.Cancelled, "cancelled"), (result.ExitCode, result.Finish));
    }

    [Fact]
    public async Task Events_follow_the_run_as_the_same_json_lines_and_end_when_the_pipe_closes()
    {
        using var h = new SessionHarness();
        h.Provider.Text("streamed answer");
        using var live = new LiveSession(h);

        // Written by the follower's task and read by this one.
        var heard = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var following = Task.Run(async () =>
        {
            await foreach (var line in live.Control.EventsAsync(live.Id, Timeout)) heard.Enqueue(line);
        }, TestContext.Current.CancellationToken);
        // Notices ping the follower until it hears one, so it is subscribed before the turn starts.
        for (int i = 0; i < 200 && heard.IsEmpty; i++)
        {
            live.Events.Emit(new KitsuneCode.Core.Events.Notice("ping"));
            await Task.Delay(25, Timeout);
        }
        Assert.False(heard.IsEmpty);
        await live.Control.SendAsync(live.Id, "go", Timeout);
        await live.FinishRunAsync();
        // The events reach the follower through the pipe after the run has finished: closing the pipe before the last one is written would cut it off.
        for (int i = 0; i < 400 && !heard.Any(l => l.Contains("\"type\":\"done\"")); i++) await Task.Delay(25, Timeout);
        live.Server.Dispose();
        await following.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var lines = heard.ToList();

        var types = lines.Select(l => JsonNode.Parse(l)!["type"]!.GetValue<string>()).ToList();
        Assert.Contains("text", types);
        Assert.Equal("done", types[^1]);
        Assert.Equal("notice", types[0]);
        Assert.Equal("streamed answer", string.Concat(lines.Select(l => JsonNode.Parse(l)!).Where(n => n["type"]!.GetValue<string>() == "text").Select(n => n["text"]!.GetValue<string>())));
        Assert.All(lines, l => Assert.NotNull(JsonNode.Parse(l)!["ts"]));
    }

    [Fact]
    public async Task Json_shapes_carry_a_format_version_and_the_documented_fields()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        var status = (await live.Control.StatusAsync(live.Id, Timeout)).ToJson();
        foreach (var field in new[] { "id", "folder", "title", "agent", "model", "effort", "live", "pid", "state", "contextTokens", "contextWindow", "contextPercent", "messages", "queued", "lastUsedAt" })
            Assert.True(status.ContainsKey(field), field);
        Assert.Equal(1, SessionStatus.FormatVersion);

        var read = live.Control.ReadJson(live.Id, null);
        Assert.Equal(1, read["formatVersion"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_fresh_session_with_no_message_is_listed_as_live_and_a_stale_pid_is_cleared()
    {
        using var h = new SessionHarness();
        using var live = new LiveSession(h);
        var control = live.Control;

        h.Store.CreateSession(new SessionInfo { Id = "ses_stale", Folder = h.Folder, LivePid = 999999 });
        var listed = await control.ListLiveAsync(h.Folder, Timeout);
        Assert.Equal([live.Id], listed.Select(s => s.Id));
        Assert.Equal(SessionStatus.Idle, listed[0].State);
        Assert.Null(h.Store.GetSession("ses_stale")!.LivePid);

        Assert.Equal([live.Id], (await control.ListLiveAsync(null, Timeout)).Select(s => s.Id));
        Assert.Empty(await control.ListLiveAsync(Path.Combine(h.Dir, "elsewhere"), Timeout));
    }

    [Fact]
    public async Task A_session_that_is_not_live_is_read_from_the_store_and_refuses_send_cancel_and_events()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            await session.RunAsync("first", CancellationToken.None);
            await session.RunAsync("second", CancellationToken.None);
        }
        var control = new SessionControl(h.Paths, h.Store);

        var status = await control.StatusAsync(id, Timeout);
        Assert.Equal((false, SessionStatus.NotLive, null), (status.Live, status.State, status.Pid));
        Assert.Equal(4, status.Messages);

        Assert.Equal(["second", "two"], control.Read(id, 2).Select(m => m.Text));
        Assert.Equal(4, control.Read(id, null).Count);
        Assert.Contains("you:\nfirst", TranscriptText.Render(control.Read(id, null)));

        await Assert.ThrowsAsync<SessionNotLiveException>(() => control.SendAsync(id, "hi", Timeout));
        await Assert.ThrowsAsync<SessionNotLiveException>(() => control.CancelAsync(id, Timeout));
        Assert.Throws<SessionNotLiveException>(() => control.EventsAsync(id, Timeout));
        var missing = await Assert.ThrowsAsync<UnknownSessionException>(() => control.StatusAsync("ses_nope", Timeout));
        Assert.Equal("No session ses_nope.", missing.Message);
        Assert.Equal($"Session {id} is not live.", (await Assert.ThrowsAsync<SessionNotLiveException>(() => control.SendAsync(id, "hi", Timeout))).Message);
    }

    [Fact]
    public async Task A_headless_run_takes_steering_and_cancel_over_the_pipe_and_closes_it_at_the_end()
    {
        using var h = new SessionHarness();
        var gate = new GateTool();
        h.Tools.Add(gate);
        h.Provider.ToolCall("gate", "{}").Text("done");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var cancel = new CancellationTokenSource();
        var server = RunCommand.StartControl(session, events, cancel)!;
        var control = new SessionControl(h.Paths, h.Store);

        var run = session.RunAsync("go", cancel.Token);
        await gate.Entered.Task.WaitAsync(Timeout);
        Assert.Equal(ControlTarget.Queued, await control.SendAsync(session.Id, "and this", Timeout));
        gate.Release.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("and this", h.Provider.Requests[1].Messages.Last(m => m.Role == Role.User).Text);
        server.Dispose();
    }

    [Fact]
    public async Task Cancel_over_a_headless_runs_pipe_ends_it_cancelled_which_the_command_reports_as_130()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        var events = new EventBroadcaster(h.Sink);
        var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var cancel = new CancellationTokenSource();
        var server = RunCommand.StartControl(session, events, cancel)!;
        var control = new SessionControl(h.Paths, h.Store);

        var run = session.RunAsync("go", cancel.Token);
        await Wait.UntilAsync(() => !(h.Provider.Requests.Count == 0), Timeout);
        // A plain run ends with its cancel, so the command waits for the session to be gone, which it is once the process lets go of the lock.
        var cancelling = control.CancelAsync(session.Id, Timeout);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(ExitCode.Cancelled, result.ExitCode);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(cancelling.IsCompleted);
        server.Dispose();
        session.Dispose();
        Assert.Equal(ControlTarget.Cancelled, await cancelling.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_session_that_holds_its_lock_but_has_no_pipe_is_ending_and_a_synthetic_message_is_labelled_by_its_source()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        using var session = h.NewSession();
        var control = new SessionControl(h.Paths, h.Store);
        Assert.Equal((true, SessionStatus.Ending), ((await control.StatusAsync(session.Id, Timeout)) is var s ? (s.Live, s.State) : default));

        await session.RunAsync("go", CancellationToken.None);
        h.Store.AppendMessage(new Message
        {
            SessionId = session.Id, Role = Role.User, AgentHash = "", Model = new ModelRef("", "", ""), Synthetic = true, Source = "output limit",
            Parts = { new TextPart { Text = "carry on" } },
        });
        string text = TranscriptText.Render(control.Read(session.Id, null));
        Assert.Contains("kc (output limit):\ncarry on", text);
        Assert.Contains("you:\ngo", text);
    }
}
