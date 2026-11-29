using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

public class AgentLoopTests
{
    sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes its text.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("echo: " + input.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task A_turn_with_a_tool_call_loops_until_the_model_stops()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Text("done");
        using var session = h.NewSession();

        var result = await session.RunAsync("please echo", CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        Assert.Equal((2, 1), (result.Totals.Steps, result.Totals.ToolCalls));
        Assert.Equal(200, result.Totals.PromptTokens);
        var stored = h.Store.Messages(session.Id);
        Assert.Equal([Role.User, Role.Assistant, Role.Assistant], stored.Select(m => m.Role));
        var call = Assert.Single(stored[1].ToolCalls);
        Assert.Equal(("echo: hi", ToolStatus.Ok), (call.Output, call.Status));
        Assert.Equal("done", stored[2].Text);
        Assert.Equal(2, h.Store.Usage(session.Id).Count);
        Assert.Equal("please echo", h.Store.GetSession(session.Id)!.Title);

        // The second call carried the tool result.
        Assert.Equal(2, h.Provider.Requests[1].Messages.Count);
        Assert.Contains(h.Provider.Requests[0].Tools, t => t.Name == "echo");
        var kinds = h.Sink.Events.Select(e => e.GetType().Name).ToList();
        Assert.Equal(["UsageReported", "ToolStarted", "ToolFinished", "TextDelta", "UsageReported", "RunDone"], kinds);
    }

    sealed class TimingOutTool : ITool
    {
        public string Name => "echo";
        public string Description => "Times out inside.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => throw new TaskCanceledException("the tool's own timeout");
    }

    [Fact]
    public async Task A_tool_that_cancels_itself_gives_the_model_an_error_and_the_run_goes_on()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new TimingOutTool());
        h.Provider.ToolCall("echo", "{}").Text("done");
        using var session = h.NewSession();

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        var call = Assert.Single(h.Store.Messages(session.Id)[1].ToolCalls);
        Assert.Equal(ToolStatus.Error, call.Status);
        Assert.Contains("cancelled", call.Output);
        Assert.Single(h.Sink.Of<RunDone>());
    }

    [Fact]
    public async Task System_prompt_includes_context_files_from_the_working_folder()
    {
        using var h = new SessionHarness();
        File.WriteAllText(Path.Combine(h.Folder, "AGENTS.md"), "Use tabs.");
        h.Provider.Text("ok");
        using var session = h.NewSession("build");
        await session.RunAsync("hi", CancellationToken.None);
        Assert.Contains("# Instructions from AGENTS.md\n\nUse tabs.", h.Provider.Requests[0].SystemPrompt);
        Assert.StartsWith("You are a coding agent", h.Provider.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task Unknown_tools_and_bad_arguments_return_errors_and_the_run_continues()
    {
        using var h = new SessionHarness();
        h.Provider.ToolCall("nope", "{}").ToolCall("echo", "{not json", "call-2").Text("gave up");
        h.Tools.Add(new EchoTool());
        using var session = h.NewSession();
        var result = await session.RunAsync("go", CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        var ends = h.Sink.Of<ToolFinished>().ToList();
        Assert.Equal(["error", "error"], ends.Select(e => e.Status));
        Assert.StartsWith("Unknown tool 'nope'", ends[0].Output);
        Assert.Contains("not valid JSON", ends[1].Output);
    }

    [Fact]
    public async Task A_dropped_stream_is_kept_incomplete_and_retried_without_stitching()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.StreamDropped, "dropped"), new TextChunk("partial"))
            .Text("whole answer");
        using var session = h.NewSession();

        var result = await session.RunAsync("hi", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var stored = h.Store.Messages(session.Id);
        Assert.Equal([MessageState.Complete, MessageState.Incomplete, MessageState.Complete], stored.Select(m => m.State));
        Assert.Equal("partial", stored[1].Text);
        Assert.Equal("whole answer", stored[2].Text);
        Assert.Single(h.Provider.Requests[1].Messages); // the partial reply isn't sent back
        var retry = Assert.Single(h.Sink.Of<RunError>());
        Assert.True(retry.Retryable);
        Assert.StartsWith("Retrying (2/3)", retry.Message);
        Assert.Equal([TimeSpan.FromSeconds(1)], h.Delays);
    }

    [Fact]
    public async Task Exhausted_retries_end_with_an_error_and_exit_1()
    {
        using var h = new SessionHarness();
        var refused = new ProviderException(ProviderErrorKind.Connection, "No server at http://x. Is a profile launched?");
        h.Provider.Fail(refused).Fail(refused).Fail(refused);
        using var session = h.NewSession();
        var result = await session.RunAsync("hi", CancellationToken.None);
        Assert.Equal(("error", 1), (result.Finish, result.ExitCode));
        Assert.Equal([true, true, false], h.Sink.Of<RunError>().Select(e => e.Retryable));
        Assert.Equal("No server at http://x. Is a profile launched?", h.Sink.Of<RunError>().Last().Message);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], h.Delays);
    }

    [Fact]
    public async Task Non_retryable_errors_stop_at_once()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "API key rejected for provider llama."));
        using var session = h.NewSession();
        var result = await session.RunAsync("hi", CancellationToken.None);
        Assert.Equal(1, result.ExitCode);
        Assert.Single(h.Provider.Requests);
    }

    [Fact]
    public async Task An_unexpected_exception_ends_the_run_with_an_error()
    {
        using var h = new SessionHarness(); // nothing scripted: the provider throws InvalidOperationException
        using var session = h.NewSession();
        var result = await session.RunAsync("hi", CancellationToken.None);
        Assert.Equal(("error", 1), (result.Finish, result.ExitCode));
        Assert.StartsWith("The run failed: ", h.Sink.Of<RunError>().Single().Message);
        Assert.Equal("error", h.Sink.Of<RunDone>().Single().Finish);
    }

    [Fact]
    public async Task A_cancelled_task_that_is_not_the_user_cancelling_ends_the_run_with_an_error()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()));
        using var session = h.NewSession();

        var result = await session.RunAsync("hi", CancellationToken.None);

        Assert.Equal(("error", 1), (result.Finish, result.ExitCode));
        Assert.Equal("error", h.Sink.Of<RunDone>().Single().Finish);
        Assert.StartsWith("The run failed: ", h.Sink.Of<RunError>().Single().Message);
    }

    [Fact]
    public async Task Cancelling_marks_the_reply_and_exits_130()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        using var session = h.NewSession();
        using var cancel = new CancellationTokenSource();
        var run = session.RunAsync("hi", cancel.Token);
        while (!h.Sink.Of<TextDelta>().Any()) await Task.Delay(10, TestContext.Current.CancellationToken);
        cancel.Cancel();
        var result = await run;
        Assert.Equal(("cancelled", 130), (result.Finish, result.ExitCode));
        Assert.Equal(MessageState.Incomplete, h.Store.Messages(session.Id)[1].State);
    }

    [Fact]
    public async Task Switching_agent_and_model_keeps_history_and_records_both()
    {
        using var h = new SessionHarness(paths => SessionHarness.AddModel(paths, "other", """{ "id": "other-id" }"""));
        h.Provider.Text("one").Text("two");
        using var session = h.NewSession("build");
        await session.RunAsync("first", CancellationToken.None);
        session.SwitchAgent("plan");
        session.SwitchModel("llama/other");
        await session.RunAsync("second", CancellationToken.None);

        var second = h.Provider.Requests[1];
        Assert.Equal(3, second.Messages.Count);
        Assert.Equal("other-id", second.Model.Id);
        Assert.StartsWith("You are a planning agent", second.SystemPrompt);
        var stored = h.Store.Messages(session.Id);
        Assert.NotEqual(stored[0].AgentHash, stored[3].AgentHash);
        Assert.Equal(["llama/local", "llama/local", "llama/other", "llama/other"], stored.Select(m => m.Model.Name));
        Assert.Equal(2, h.Store.AgentSnapshots(session.Id).Count);
        Assert.Equal(("plan", "llama/other"), (h.Store.GetSession(session.Id)!.LastAgent, h.Store.GetSession(session.Id)!.LastModel));
    }

    [Fact]
    public void Reloading_the_agent_takes_its_changed_file_and_keeps_the_model_and_effort_even_a_model_disabled_since()
    {
        using var h = new SessionHarness(paths => SessionHarness.AddModel(paths, "other", """{ "id": "other-id" }"""));
        var services = h.Services();
        using var session = AgentSession.Create(services, h.Sink, h.Folder, "build", null);
        session.SetReasoningEffort("high");
        string file = session.Agent.Config.File!;

        AgentStore.SetTool(file, "mcp__files__*", Permission.Off);
        services.Config = ConfigLoader.Load(h.Paths);
        session.ReloadAgent();
        Assert.Equal(Permission.Off, session.Agent.Config.Tools["mcp__files__*"]);
        Assert.Equal(("llama/local", "high"), (session.Model.Name, session.ReasoningEffort));

        session.SwitchModel("llama/other");
        SessionHarness.EditLlama(h.Paths, text => text.Replace("""{ "id": "other-id" }""", """{ "id": "other-id", "disabled": true }"""));
        AgentStore.SetTool(file, "mcp__files__*", null);
        services.Config = ConfigLoader.Load(h.Paths);
        session.ReloadAgent();
        Assert.False(session.Agent.Config.Tools.ContainsKey("mcp__files__*"));
    }

    [Fact]
    public async Task Resume_restores_agent_and_model_and_refuses_a_live_session()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        string id;
        using (var session = h.NewSession("plan"))
        {
            id = session.Id;
            await session.RunAsync("first", CancellationToken.None);
            var services = h.Services();
            var other = new SessionServices { Config = services.Config, Store = services.Store, Providers = services.Providers, Tools = services.Tools, ProcessId = Environment.ProcessId + 1 };
            var refused = Assert.Throws<SessionLockedException>(() => AgentSession.Resume(other, h.Sink, id, null, null));
            Assert.Contains($"pid {Environment.ProcessId}", refused.Message);
        }
        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.Equal("plan", resumed.Agent.Name);
        await resumed.RunAsync("second", CancellationToken.None);
        Assert.Equal(3, h.Provider.Requests[1].Messages.Count);
    }
}

public class SessionControllerTests
{
    [Fact]
    public async Task Commands_drive_a_session()
    {
        using var h = new SessionHarness();
        h.Provider.Hang().Text("ok");
        using var session = h.NewSession();
        var controller = new SessionController(session);

        controller.Execute(new SendMessage("hi"));
        var run = controller.CurrentRun!;
        Assert.Throws<SessionException>(() => controller.Execute(new SendMessage("again")));
        while (!h.Sink.Of<KitsuneCode.Core.Events.TextDelta>().Any()) await Task.Delay(10, TestContext.Current.CancellationToken);
        controller.Execute(new CancelRun());
        Assert.Equal(130, (await run).ExitCode);

        controller.Execute(new SwitchAgent("plan"));
        controller.Execute(new SetEffort("high"));
        Assert.Equal(("plan", "high"), (session.Agent.Name, session.EffectiveEffort));
        Assert.Throws<SessionException>(() => controller.Execute(new SetEffort("extreme")));
        controller.Execute(new SendMessage("again"));
        Assert.Equal(0, (await controller.CurrentRun!).ExitCode);
        Assert.Equal("high", h.Provider.Requests[1].ReasoningEffort);
    }
}
