using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Tests.Agent;

/// <summary>Waiting, pending input, answers and switching, over the pipe against an in-process session on a scripted model.</summary>
public class FullControlTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- waiting
    [Fact]
    public async Task Wait_returns_0_for_a_finished_turn_with_the_final_answer_and_send_wait_does_the_same()
    {
        using var f = new Fixture();
        f.Harness.Provider.Text("first answer").Text("second answer");
        f.Start();

        var sent = await f.Control.SendAndWaitAsync(f.Id, "go", null, Token);
        Assert.Equal(("finished", 0, "first answer", ControlTarget.Started), (sent.Outcome, sent.ExitCode, sent.Answer, sent.SendResult));
        Assert.Equal("stop", sent.Done!["finish"]!.GetValue<string>());

        // Idle: wait answers at once with the last turn.
        var idle = await f.Control.WaitAsync(f.Id, null, Token);
        Assert.Equal(("finished", 0, "first answer"), (idle.Outcome, idle.ExitCode, idle.Answer));

        var again = await f.Control.SendAndWaitAsync(f.Id, "more", TimeSpan.FromSeconds(30), Token);
        Assert.Equal("second answer", again.Answer);
    }

    [Fact]
    public async Task Wait_follows_a_running_turn_to_its_end()
    {
        using var f = new Fixture();
        var gate = new GateTool();
        f.Harness.Tools.Add(gate);
        f.Harness.Provider.ToolCall("gate", "{}").Text("done");
        f.Start();
        f.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, Token);

        var waiting = f.Control.WaitAsync(f.Id, null, Token);
        await Task.Delay(200, Token);
        Assert.False(waiting.IsCompleted);
        gate.Release.SetResult();
        var outcome = await waiting.WaitAsync(Patience, Token);
        Assert.Equal(("finished", 0, "done"), (outcome.Outcome, outcome.ExitCode, outcome.Answer));
    }

    [Fact]
    public async Task Wait_times_out_with_5_and_a_cancel_ends_it_with_130()
    {
        using var f = new Fixture();
        f.Harness.Provider.Hang();
        f.Start();
        f.Controller.Execute(new SendMessage("go"));
        await Wait.UntilAsync(() => !(f.Harness.Provider.Requests.Count == 0), Token);

        var timeout = await f.Control.WaitAsync(f.Id, TimeSpan.FromMilliseconds(300), Token);
        Assert.Equal(("timeout", ExitCode.Timeout), (timeout.Outcome, timeout.ExitCode));

        var waiting = f.Control.WaitAsync(f.Id, null, Token);
        await f.Control.CancelAsync(f.Id, Token);
        var cancelled = await waiting.WaitAsync(Patience, Token);
        Assert.Equal(("finished", ExitCode.Cancelled), (cancelled.Outcome, cancelled.ExitCode));
        Assert.Equal("cancelled", cancelled.Done!["finish"]!.GetValue<string>());
        Assert.Null(cancelled.Answer);
    }

    [Fact]
    public async Task A_run_limit_ends_the_wait_with_3()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new AskTool(_ => Task.FromResult("x")));
        h.Provider.ToolCall("ask", "{}").Text("never reached");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits { MaxSteps = 1 }, null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);

        var outcome = await control.SendAndWaitAsync(session.Id, "go", null, Token);
        Assert.Equal(("finished", ExitCode.Limit), (outcome.Outcome, outcome.ExitCode));
        Assert.Equal("limit", outcome.Done!["finish"]!.GetValue<string>());
        await control.EndAsync(session.Id, Token);
        await running.WaitAsync(Patience, Token);
    }

    // ---- pending input and answers
    [Fact]
    public async Task A_permission_is_pending_exit_4_and_answering_it_lets_the_turn_finish()
    {
        using var f = Asking(Permission);
        var first = await f.Control.SendAndWaitAsync(f.Id, "go", null, Token);
        Assert.Equal(("pending", ExitCode.InputPending), (first.Outcome, first.ExitCode));
        var pending = Assert.Single(first.Pending);
        Assert.Equal(PendingInfo.Permission, pending.Kind);
        Assert.Equal("bash", pending.Details["tool"]!.GetValue<string>());
        Assert.Equal("rm", pending.Details["remembers"]!.GetValue<string>());
        Assert.Contains("rm -rf build", pending.Details["text"]!.GetValue<string>());
        Assert.Equal(PendingInput.WaitingForPermission, (await f.Control.StatusAsync(f.Id, Token)).State);

        var listed = Assert.Single(await f.Control.PendingAsync(f.Id, Token));
        Assert.Equal(pending.Id, listed.Id);
        await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.Permission("always"), Token);

        var done = await f.Control.WaitAsync(f.Id, null, Token);
        Assert.Equal(("finished", 0), (done.Outcome, done.ExitCode));
        Assert.Equal("AlwaysAllow", f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
        Assert.Empty(await f.Control.PendingAsync(f.Id, Token));
    }

    [Theory]
    [InlineData("allow", "AllowOnce")]
    [InlineData("deny", "Deny")]
    public async Task Permissions_are_answered_allow_or_deny(string word, string expected)
    {
        using var f = Asking(Permission);
        var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();
        await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.Permission(word), Token);
        await f.Control.WaitAsync(f.Id, null, Token);
        Assert.Equal(expected, f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
    }

    [Fact]
    public async Task An_elicitation_is_answered_with_json_or_declined()
    {
        foreach (var answer in new[] { "{\"name\":\"Robin\"}", "decline" })
        {
            using var f = Asking(async (fixture, ct) =>
            {
                var request = new ElicitRequestParams
                {
                    Message = "Who are you?",
                    RequestedSchema = new ElicitRequestParams.RequestSchema
                    {
                        Properties = { ["name"] = new ElicitRequestParams.StringSchema { Title = "Name" } },
                        Required = ["name"],
                    },
                };
                var result = await fixture.Pending.WrapElicitation(null).ElicitAsync("who-server", request, ct);
                return $"{result.Action}:{(result.Content?.TryGetValue("name", out var v) == true ? v.GetString() : string.Empty)}";
            });
            var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();
            Assert.Equal(PendingInfo.Elicitation, pending.Kind);
            Assert.Equal(("who-server", "Who are you?"), (pending.Details["server"]!.GetValue<string>(), pending.Details["message"]!.GetValue<string>()));
            Assert.NotNull(pending.Details["schema"]);
            await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, [answer]), Token);
            await f.Control.WaitAsync(f.Id, null, Token);
            string output = f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output;
            Assert.Equal(answer == "decline" ? "decline:" : "accept:Robin", output);
        }
    }

    [Fact]
    public async Task A_question_is_answered_by_label_other_text_or_several_labels_and_can_be_declined()
    {
        using (var f = Asking(Ask))
        {
            var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();
            Assert.Equal(PendingInfo.Question, pending.Kind);
            Assert.Equal(2, pending.Details["questions"]!.AsArray().Count);
            await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["Blue", "S|L"]), Token);
            await f.Control.WaitAsync(f.Id, null, Token);
            Assert.Equal("Blue;S+L", f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
        }
        using (var f = Asking(Ask))
        {
            var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();
            await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["other:Green", "L"]), Token);
            await f.Control.WaitAsync(f.Id, null, Token);
            Assert.Equal("|Green;L", f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
        }
        using (var f = Asking(Ask))
        {
            var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();
            await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["decline"]), Token);
            await f.Control.WaitAsync(f.Id, null, Token);
            Assert.Equal("declined", f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
        }
    }

    [Fact]
    public async Task Answers_that_do_not_fit_a_wrong_id_and_a_late_answer_are_refused_without_losing_the_ask()
    {
        using var f = Asking(Ask);
        var pending = (await f.Control.SendAndWaitAsync(f.Id, "go", null, Token)).Pending.Single();

        var wrongId = await Assert.ThrowsAsync<SessionException>(() => f.Control.AnswerAsync(f.Id, "p99", PendingAnswers.Permission("allow"), Token));
        Assert.Equal("No pending input p99.", wrongId.Message);
        var badLabel = await Assert.ThrowsAsync<SessionException>(() => f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["Purple", "S"]), Token));
        Assert.Contains("'Purple' is not an option of question 1", badLabel.Message);
        var tooFew = await Assert.ThrowsAsync<SessionException>(() => f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["Red"]), Token));
        Assert.Contains("asked 2 questions", tooFew.Message);
        var wrongKind = await Assert.ThrowsAsync<SessionException>(() => f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.Permission("allow"), Token));
        Assert.Contains("Questions are answered", wrongKind.Message);
        Assert.Single(await f.Control.PendingAsync(f.Id, Token));   // still waiting

        await f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["Red", "S"]), Token);
        var late = await Assert.ThrowsAsync<SessionException>(() => f.Control.AnswerAsync(f.Id, pending.Id, PendingAnswers.For(pending, ["Blue", "L"]), Token));
        Assert.Equal($"{pending.Id} was already answered.", late.Message);
        await f.Control.WaitAsync(f.Id, null, Token);
        Assert.Equal("Red;S", f.Harness.Provider.Requests[1].Messages.SelectMany(m => m.ToolCalls).Single().Output);
    }

    [Fact]
    public async Task The_first_answer_wins_between_a_window_and_the_cli_and_the_window_closes_when_the_cli_answers()
    {
        var pending = new PendingInput();
        var windowToken = CancellationToken.None;
        var window = new TaskCompletionSource<PermissionAnswer>();
        var prompt = pending.WrapPermission(new FakeWindow(window, t => windowToken = t));
        var request = new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool");

        // The CLI answers first: the window's ask is cancelled (its dialog closes) and the CLI's answer is used.
        var asked = prompt.AskAsync(request, Token);
        Assert.Equal(PendingInput.WaitingForPermission, pending.Waiting);
        pending.Answer(pending.List().Single().Id, PendingAnswers.Permission("always"));
        Assert.Equal(PermissionAnswer.AlwaysAllow, await asked.WaitAsync(Patience, Token));
        Assert.True(windowToken.IsCancellationRequested);
        Assert.Null(pending.Waiting);

        // The window answers first: a later CLI answer is "already answered".
        var window2 = new TaskCompletionSource<PermissionAnswer>();
        var asked2 = pending.WrapPermission(new FakeWindow(window2, _ => { })).AskAsync(request, Token);
        string id = pending.List().Single().Id;
        window2.SetResult(PermissionAnswer.Deny);
        Assert.Equal(PermissionAnswer.Deny, await asked2.WaitAsync(Patience, Token));
        Assert.Equal($"{id} was already answered.", Assert.Throws<SessionException>(() => pending.Answer(id, PendingAnswers.Permission("allow"))).Message);
    }

    [Fact]
    public async Task An_answer_given_while_the_request_is_still_being_announced_is_taken()
    {
        var pending = new PendingInput();
        pending.Opened += info => pending.Answer(info.Id, PendingAnswers.Permission("allow"));
        var request = new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool");

        var answer = await pending.WrapPermission(null).AskAsync(request, Token).WaitAsync(Patience, Token);

        Assert.Equal(PermissionAnswer.AllowOnce, answer);
        Assert.Null(pending.Waiting);
    }

    [Fact]
    public async Task A_cancelled_run_ends_its_pending_input()
    {
        using var f = Asking(Permission);
        await f.Control.SendAndWaitAsync(f.Id, "go", null, Token);
        Assert.Single(f.Pending.List());
        await f.Control.CancelAsync(f.Id, Token);
        var done = await f.Control.WaitAsync(f.Id, null, Token);
        Assert.Equal(ExitCode.Cancelled, done.ExitCode);
        Assert.Empty(f.Pending.List());
    }

    // ---- switching
    [Fact]
    public async Task Agent_model_and_effort_switch_between_turns_and_are_refused_while_running()
    {
        using var f = new Fixture();
        var gate = new GateTool();
        f.Harness.Tools.Add(gate);
        f.Harness.Provider.ToolCall("gate", "{}").Text("done");
        f.Start();

        var plan = await f.Control.SwitchAsync(f.Id, ControlTarget.SwitchAgent, "plan", Token);
        Assert.Equal("plan", plan.Agent);
        Assert.Equal("plan", f.Session.Agent.Name);
        var effort = await f.Control.SwitchAsync(f.Id, ControlTarget.SwitchEffort, "high", Token);
        Assert.Equal("high", effort.Effort);
        var model = await f.Control.SwitchAsync(f.Id, ControlTarget.SwitchModel, "llama/local", Token);
        Assert.Equal("llama/local", model.Model);
        var unknown = await Assert.ThrowsAsync<SessionException>(() => f.Control.SwitchAsync(f.Id, ControlTarget.SwitchAgent, "nope", Token));
        Assert.Contains("nope", unknown.Message);
        var badLevel = await Assert.ThrowsAsync<SessionException>(() => f.Control.SwitchAsync(f.Id, ControlTarget.SwitchEffort, "extreme", Token));
        Assert.Contains("extreme", badLevel.Message);

        f.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, Token);
        var refused = await Assert.ThrowsAsync<SessionException>(() => f.Control.SwitchAsync(f.Id, ControlTarget.SwitchAgent, "build", Token));
        Assert.Equal(ConsoleCommands.RunInProgress, refused.Message);
        Assert.Equal("plan", f.Session.Agent.Name);
        gate.Release.SetResult();
        await f.FinishRunAsync();
    }

    [Fact]
    public async Task End_is_refused_by_a_session_that_is_not_interactive()
    {
        using var f = new Fixture().Start();
        var refused = await Assert.ThrowsAsync<SessionException>(() => f.Control.EndAsync(f.Id, Token));
        Assert.Contains("--cli-interactive", refused.Message);
    }

    // ---- --cli-interactive
    [Fact]
    public async Task An_interactive_run_stays_alive_across_turns_waits_on_an_ask_and_ends_on_end()
    {
        using var h = new SessionHarness();
        var pending = new PendingInput();
        h.Tools.Add(new AskTool(ct => pending.WrapPermission(null)
            .AskAsync(new PermissionRequest("bash", JsonDocument.Parse("{}").RootElement, "bash: ls", "the bash tool"), ct).ContinueWith(t => t.Result.ToString(), TaskScheduler.Default)));
        h.Provider.Text("first").ToolCall("ask", "{}").Text("after the ask").Text("third");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, pending, new RunLimits(), null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);

        // Alive and idle before any turn; a turn ends and it stays alive.
        Assert.Equal(SessionStatus.Idle, (await control.StatusAsync(session.Id, Token)).State);
        var first = await control.SendAndWaitAsync(session.Id, "one", null, Token);
        Assert.Equal(("first", 0), (first.Answer, first.ExitCode));
        Assert.False(running.IsCompleted);

        // An ask waits (not denied) until answered.
        var asked = await control.SendAndWaitAsync(session.Id, "two", null, Token);
        Assert.Equal(ExitCode.InputPending, asked.ExitCode);
        await control.AnswerAsync(session.Id, asked.Pending.Single().Id, PendingAnswers.Permission("allow"), Token);
        var second = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(("after the ask", 0), (second.Answer, second.ExitCode));
        Assert.Equal("AllowOnce", h.Provider.Requests[2].Messages.SelectMany(m => m.ToolCalls).Single().Output);

        Assert.Equal(ControlTarget.Started, await control.SendAsync(session.Id, "three", Token));
        await control.EndAsync(session.Id, Token);
        Assert.Equal(0, await running.WaitAsync(Patience, Token));
    }

    [Fact]
    public async Task In_an_interactive_run_cancel_stops_only_the_turn_and_the_next_send_works()
    {
        using var h = new SessionHarness();
        h.Provider.Hang().Text("back again");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync("start", "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(() => !(h.Provider.Requests.Count == 0), Token);

        Assert.Equal(ControlTarget.Cancelled, await control.CancelAsync(session.Id, Token));
        var cancelled = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(ExitCode.Cancelled, cancelled.ExitCode);
        Assert.False(running.IsCompleted);

        var next = await control.SendAndWaitAsync(session.Id, "again", null, Token);
        Assert.Equal(("back again", 0), (next.Answer, next.ExitCode));
        await control.EndAsync(session.Id, Token);
        Assert.Equal(0, await running.WaitAsync(Patience, Token));
    }

    [Fact]
    public async Task An_interactive_run_carries_out_console_commands_itself_and_starts_a_continue_as_its_own_turn()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "offline")).Text("carried on");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);

        var titled = await control.CommandAsync(session.Id, "title", "Headless", Token);
        Assert.Equal(("Headless", "Renamed the session to \"Headless\"."), (titled.Status.Title, titled.Result.Text));
        var nothing = await Assert.ThrowsAsync<SessionException>(() => control.CommandAsync(session.Id, "continue", string.Empty, Token));
        Assert.StartsWith("Nothing to continue", nothing.Message);

        var failed = await control.SendAndWaitAsync(session.Id, "one", null, Token);
        Assert.Equal("error", failed.Done!["finish"]!.GetValue<string>());
        await control.CommandAsync(session.Id, "continue", string.Empty, Token);
        var carried = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(("carried on", 0), (carried.Answer, carried.ExitCode));

        await control.EndAsync(session.Id, Token);
        Assert.Equal(0, await running.WaitAsync(Patience, Token));
    }

    [Fact]
    public async Task A_compact_command_ends_with_a_done_event_so_a_wait_returns_its_outcome()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two").Fail(new ProviderException(ProviderErrorKind.Auth, "offline")).Text("THE SUMMARY");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);
        await control.SendAndWaitAsync(session.Id, "first", null, Token);
        await control.SendAndWaitAsync(session.Id, "second", null, Token);

        await control.CommandAsync(session.Id, "compact", string.Empty, Token);
        var failed = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(("error", ExitCode.Failure), (failed.Done!["finish"]!.GetValue<string>(), failed.ExitCode));

        await control.CommandAsync(session.Id, "compact", string.Empty, Token);
        var compacted = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(("compacted", ExitCode.Ok), (compacted.Done!["finish"]!.GetValue<string>(), compacted.ExitCode));
        Assert.Null(compacted.Answer);
        Assert.Contains(h.Store.Messages(session.Id), m => m.Parts.OfType<Core.Conversation.CompactionPart>().Any());

        await control.EndAsync(session.Id, Token);
        Assert.Equal(0, await running.WaitAsync(Patience, Token));
    }

    [Fact]
    public async Task A_continue_in_an_interactive_run_keeps_the_limits_the_run_was_started_with()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new AskTool(_ => Task.FromResult("x")));
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "offline")).ToolCall("ask", "{}").Text("never reached");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits { MaxSteps = 1 }, null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);
        var failed = await control.SendAndWaitAsync(session.Id, "go", null, Token);
        Assert.Equal("error", failed.Done!["finish"]!.GetValue<string>());

        await control.CommandAsync(session.Id, "continue", string.Empty, Token);
        var continued = await control.WaitAsync(session.Id, null, Token);

        Assert.Equal(("limit", ExitCode.Limit), (continued.Done!["finish"]!.GetValue<string>(), continued.ExitCode));
        await control.EndAsync(session.Id, Token);
        await running.WaitAsync(Patience, Token);
    }

    [Fact]
    public async Task A_compact_command_that_throws_ends_with_a_done_event_and_the_run_goes_on()
    {
        using var h = new SessionHarness();
        File.WriteAllText(Path.Combine(h.Paths.AgentsDir, "lost.json"), """{ "name": "lost", "systemPrompt": "sys", "compaction": { "promptFile": "C:/no/such/prompt.md" } }""");
        h.Provider.Text("one").Text("two").Text("three");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, "lost", null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), null);
        var running = run.RunAsync(string.Empty, "startup");
        var control = new SessionControl(h.Paths, h.Store);
        await Wait.UntilAsync(async () => await ReachableAsync(control, session.Id), Token);
        await control.SendAndWaitAsync(session.Id, "first", null, Token);
        await control.SendAndWaitAsync(session.Id, "second", null, Token);

        await control.CommandAsync(session.Id, "compact", string.Empty, Token);
        var failed = await control.WaitAsync(session.Id, null, Token);
        Assert.Equal(("error", ExitCode.Failure), (failed.Done!["finish"]!.GetValue<string>(), failed.ExitCode));
        Assert.Contains(h.Sink.Of<Core.Events.RunError>(), e => e.Message.Contains("compaction prompt file"));

        var next = await control.SendAndWaitAsync(session.Id, "third", null, Token);
        Assert.Equal(("three", 0), (next.Answer, next.ExitCode));
        await control.EndAsync(session.Id, Token);
        Assert.Equal(0, await running.WaitAsync(Patience, Token));
    }

    [Fact]
    public async Task Console_commands_over_the_pipe_reply_with_status_and_result_and_refuse_during_a_turn()
    {
        using var f = new Fixture();
        var gate = new GateTool();
        f.Harness.Tools.Add(gate);
        f.Harness.Provider.Text("first").ToolCall("gate", "{}").Text("done");
        f.Start();
        await f.Control.SendAndWaitAsync(f.Id, "one", null, Token);

        var undone = await f.Control.CommandAsync(f.Id, "undo", string.Empty, Token);
        Assert.Equal("one", undone.Result.Undone!.Prompt);
        Assert.Empty(undone.Result.Undone.ChangedFiles);
        Assert.StartsWith("Undid the last turn.", undone.Result.Text);
        Assert.Equal(0, undone.Status.Messages);
        var unknown = await Assert.ThrowsAsync<SessionException>(() => f.Control.CommandAsync(f.Id, "nosuch", string.Empty, Token));
        Assert.Equal("Unknown command nosuch.", unknown.Message);

        f.Controller.Execute(new SendMessage("go"));
        await gate.Entered.Task.WaitAsync(Patience, Token);
        var refused = await Assert.ThrowsAsync<SessionException>(() => f.Control.CommandAsync(f.Id, "clear", string.Empty, Token));
        Assert.Equal(ConsoleCommands.RunInProgress, refused.Message);
        Assert.Equal("Mid-turn", (await f.Control.CommandAsync(f.Id, "title", "Mid-turn", Token)).Status.Title);
        gate.Release.SetResult();
        await f.FinishRunAsync();
    }

    [Fact]
    public async Task An_interactive_run_ends_by_itself_after_the_idle_timeout()
    {
        using var h = new SessionHarness();
        h.Provider.Text("hi");
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        var run = new InteractiveRun(session, events, new PendingInput(), new RunLimits(), TimeSpan.FromMilliseconds(600));
        Assert.Equal(0, await run.RunAsync("hello", "startup").WaitAsync(Patience, Token));
        Assert.Equal("hi", h.Store.Messages(session.Id).Last(m => m.Role == KitsuneCode.Core.Conversation.Role.Assistant).Text);
    }

    [Fact]
    public async Task The_kc_process_with_cli_interactive_ends_with_exit_0_on_kc_end()
    {
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, "run", "--cli-interactive");
        kc.StandardInput.Close();
        string id = await SessionIdAsync(kc);

        using var quiet = StartKc(dir.Path, "wait", id, "--quiet");
        await quiet.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal((0, string.Empty), (quiet.ExitCode, await quiet.StandardOutput.ReadToEndAsync(Token)));

        using var end = StartKc(dir.Path, "end", id);
        await end.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(0, end.ExitCode);

        // kc end returns once the process has released the session, so it is not listed as live any more.
        using var status = StartKc(dir.Path, "status", id, "--json");
        await status.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.DoesNotContain("\"live\":true", await status.StandardOutput.ReadToEndAsync(Token));
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(0, kc.ExitCode);
    }

    [Fact]
    public async Task The_kc_process_with_cli_interactive_names_its_session_while_its_stdin_is_still_open()
    {
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, "run", "--cli-interactive");

        string id = await SessionIdAsync(kc);

        using var end = StartKc(dir.Path, "end", id);
        await end.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(0, end.ExitCode);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(0, kc.ExitCode);
    }

    [Fact]
    public async Task Kc_command_runs_a_console_command_of_a_live_session_and_prints_its_result_or_json()
    {
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, "run", "--cli-interactive");
        kc.StandardInput.Close();
        string id = await SessionIdAsync(kc);

        var titled = await RunKcAsync(dir.Path, "command", id, "title", "pipe", "test");
        Assert.Equal((0, "Renamed the session to \"pipe test\".\n"), (titled.Exit, titled.Output.ReplaceLineEndings("\n")));

        var json = await RunKcAsync(dir.Path, "command", id, "title", "again", "--json");
        var parsed = JsonNode.Parse(json.Output)!;
        Assert.Equal(0, json.Exit);
        Assert.Equal((1, id, "again", "Renamed the session to \"again\"."), (parsed["formatVersion"]!.GetValue<int>(), parsed["id"]!.GetValue<string>(), parsed["status"]!["title"]!.GetValue<string>(), parsed["result"]!.GetValue<string>()));
        Assert.Null(parsed["undone"]);

        var status = await RunKcAsync(dir.Path, "status", id, "--json");
        Assert.Equal("again", JsonNode.Parse(status.Output)!["title"]!.GetValue<string>());

        var unknown = await RunKcAsync(dir.Path, "command", id, "nosuch");
        Assert.Equal(1, unknown.Exit);
        Assert.Contains("Unknown command nosuch.", unknown.Error);

        var noCommand = await RunKcAsync(dir.Path, "command", id);
        Assert.Equal(2, noCommand.Exit);
        Assert.Contains("a command is needed", noCommand.Error);

        var end = await RunKcAsync(dir.Path, "end", id);
        Assert.Equal(0, end.Exit);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);

        var gone = await RunKcAsync(dir.Path, "command", id, "title", "late");
        Assert.Equal(1, gone.Exit);
    }

    [Fact]
    public async Task Kc_command_is_refused_from_a_process_a_tool_started()
    {
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, ["command", "ses_none", "title", "x"], (KitsuneCode.Core.Processes.ToolProcess.Variable, "1"));
        kc.StandardInput.Close();
        string error = await kc.StandardError.ReadToEndAsync(Token);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);

        Assert.Equal(1, kc.ExitCode);
        Assert.Contains("kc command is the user's", error);
    }

    [Fact]
    public async Task The_kc_process_with_cli_interactive_ends_with_exit_0_on_SIGTERM()
    {
        OnlyOn.Linux();
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, "run", "--cli-interactive");
        kc.StandardInput.Close();
        await SessionIdAsync(kc);
        using var signal = Process.Start("kill", ["-TERM", kc.Id.ToString()])!;
        await signal.WaitForExitAsync(Token);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(0, kc.ExitCode);
    }

    [Fact]
    public async Task Plain_kc_run_is_unchanged_it_needs_a_prompt_and_rejects_the_interactive_only_option()
    {
        using var dir = new TempDir();
        using var empty = StartKc(dir.Path, "run");
        empty.StandardInput.Close();
        await empty.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal((2, true), (empty.ExitCode, (await empty.StandardError.ReadToEndAsync(Token)).Contains("no prompt on stdin")));

        // With a prompt on stdin, so the option itself is what is refused.
        using var idle = StartKc(dir.Path, "run", "--idle-timeout", "5m");
        await idle.StandardInput.WriteAsync("go");
        idle.StandardInput.Close();
        await idle.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        Assert.Equal(2, idle.ExitCode);
        Assert.Contains("--idle-timeout needs --cli-interactive", await idle.StandardError.ReadToEndAsync(Token));
    }

    [Fact]
    public async Task Help_lists_the_commands_and_the_exit_codes()
    {
        using var dir = new TempDir();
        using var kc = StartKc(dir.Path, "--help");
        kc.StandardInput.Close();
        string text = await kc.StandardOutput.ReadToEndAsync(Token);
        await kc.WaitForExitAsync(Token);
        Assert.Equal(0, kc.ExitCode);
        foreach (var expected in new[] { "kc wait", "kc pending", "kc answer", "kc end", "--cli-interactive", "Exit codes:", "4    kc wait", "5    kc wait", "130", "--quiet", "final answer" })
        {
            Assert.Contains(expected, text);
        }
    }

    /// <summary>A session whose "ask" tool puts <paramref name="ask"/> to the user; the model calls it once and then answers.</summary>
    private static Fixture Asking(Func<Fixture, CancellationToken, Task<string>> ask)
    {
        var fixture = new Fixture();
        fixture.Harness.Tools.Add(new AskTool(ct => ask(fixture, ct)));
        fixture.Harness.Provider.ToolCall("ask", "{}").Text("all done");
        return fixture.Start();
    }

    private static Task<string> Permission(Fixture f, CancellationToken ct) =>
        f.Pending.WrapPermission(null).AskAsync(new PermissionRequest("bash", JsonDocument.Parse("""{"command":"rm -rf build"}""").RootElement, "bash: rm -rf build", "rm"), ct)
            .ContinueWith(t => t.Result.ToString(), TaskScheduler.Default);

    private static IReadOnlyList<Question> Questions() =>
    [
        new Question("Which colour?", "Colour", [new QuestionOption("Red", "warm"), new QuestionOption("Blue", "cold")], false),
        new Question("Which sizes?", "Sizes", [new QuestionOption("S", "small"), new QuestionOption("L", "large")], true),
    ];

    private static Task<string> Ask(Fixture f, CancellationToken ct) =>
        f.Pending.WrapQuestions(null).AskAsync(Questions(), ct).ContinueWith(
            t =>
                t.Result is null ? "declined" : string.Join(";", t.Result.Select(a => string.Join("+", a.Chosen) + (a.Other is null ? string.Empty : $"|{a.Other}"))),
            TaskScheduler.Default);

    private static async Task<bool> ReachableAsync(SessionControl control, string id)
    {
        try
        {
            return (await control.StatusAsync(id, Token)).Live;
        }
        catch (SessionException)
        {
            return false;
        }
    }

    // ---- the real process
    private static async Task<(int Exit, string Output, string Error)> RunKcAsync(string home, params string[] args)
    {
        using var kc = StartKc(home, args);
        kc.StandardInput.Close();
        var error = kc.StandardError.ReadToEndAsync(Token);
        string output = await kc.StandardOutput.ReadToEndAsync(Token).WaitAsync(Patience, Token);
        await kc.WaitForExitAsync(Token).WaitAsync(Patience, Token);
        return (kc.ExitCode, output, await error);
    }

    private static Process StartKc(string home, params string[] args) => StartKc(home, args, environment: null);

    private static Process StartKc(string home, string[] args, (string Name, string Value)? environment)
    {
        var paths = new Core.Config.KitsunePaths(Path.Combine(home, ".config", "kitsunecode"));
        if (!Directory.Exists(paths.ProvidersDir))
        {
            KitsuneCode.Tests.Config.TestProviders.Bootstrap(paths);
        }

        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = home,
        };
        KitsuneCode.Tests.KcProcess.Utf8(start);
        KitsuneCode.Tests.KcProcess.Isolate(start, home);
        if (environment is { } variable)
        {
            start.Environment[variable.Name] = variable.Value;
        }

        return Process.Start(start)!;
    }

    private static async Task<string> SessionIdAsync(Process kc)
    {
        for (int i = 0; i < 200; i++)
        {
            string? line = await kc.StandardOutput.ReadLineAsync(Token).AsTask().WaitAsync(Patience, Token);
            if (line is null)
            {
                break;
            }

            if (JsonNode.Parse(line)?["type"]?.GetValue<string>() == "session")
            {
                return JsonNode.Parse(line)!["id"]!.GetValue<string>();
            }
        }
        throw new InvalidOperationException("kc printed no session event");
    }

    private sealed class Fixture : IDisposable
    {
        public SessionHarness Harness { get; } = new();
        public PendingInput Pending { get; } = new();
        public AgentSession Session { get; private set; } = null!;
        public SessionController Controller { get; private set; } = null!;
        public ControlServer Server { get; private set; } = null!;
        public SessionControl Control { get; private set; } = null!;
        public string Id => Session.Id;

        public Fixture Start()
        {
            var events = new EventBroadcaster(Harness.Sink);
            Session = AgentSession.Create(Harness.Services(), events, Harness.Folder, null, null);
            Controller = new SessionController(Session);
            Server = new ControlServer(Session.Id, ControlTarget.ForController(Controller, Pending), events);
            Control = new SessionControl(Harness.Paths, Harness.Store);
            return this;
        }

        public async Task FinishRunAsync()
        {
            if (Controller.CurrentRun is { } run)
            {
                await run.WaitAsync(Patience, Token);
            }
        }

        public void Dispose()
        {
            Server.Dispose();
            Session.Dispose();
            Harness.Dispose();
        }
    }

    private sealed class FakeWindow(TaskCompletionSource<PermissionAnswer> answer, Action<CancellationToken> seen) : IPermissionPrompt
    {
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            seen(cancellationToken);
            return answer.Task.WaitAsync(cancellationToken);
        }
    }
}
