using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

public class ContinueTests
{
    [Fact]
    public async Task A_turn_whose_stream_kept_dropping_after_a_tool_step_carries_on_from_the_tool_results_without_a_new_message()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        var dropped = new ProviderException(ProviderErrorKind.StreamDropped, "dropped");
        h.Provider.ToolCall("echo", """{"text":"hi"}""").Fail(dropped, new TextChunk("half")).Fail(dropped).Fail(dropped).Text("done");
        using var session = h.NewSession();
        var failed = await session.RunAsync("go", CancellationToken.None);
        Assert.Equal("error", failed.Finish);
        Assert.True(session.CanContinue);

        var result = await session.ContinueAsync(CancellationToken.None);

        Assert.Equal(("stop", 0), (result.Finish, result.ExitCode));
        var sent = h.Provider.Requests[^1].Messages;
        Assert.Equal([Role.User, Role.Assistant], sent.Select(m => m.Role));
        Assert.Equal("echo: hi", sent[^1].ToolCalls.Single().Output);
        Assert.Equal(["go"], session.Messages.Where(m => m.Role == Role.User).Select(m => m.Text));
        Assert.Equal("done", session.Context()[^1].Text);
        Assert.False(session.CanContinue);
        Assert.Equal("go", session.LastTurn()!.Prompt);
    }

    [Fact]
    public async Task A_prompt_that_got_no_reply_is_answered_and_an_answered_one_is_refused()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "dropped")).Text("answer");
        using var session = h.NewSession();
        var controller = new SessionController(session);
        Assert.False(session.CanContinue);
        Assert.Throws<SessionException>(() => controller.Execute(new ContinueRun()));

        await session.RunAsync("question", CancellationToken.None);
        controller.Execute(new ContinueRun());
        await controller.CurrentRun!;

        Assert.Equal(["question", "answer"], session.Context().Select(m => m.Text));
        Assert.StartsWith("Nothing to continue", Assert.Throws<SessionException>(() => controller.Execute(new ContinueRun())).Message);
    }

    [Fact]
    public async Task A_reply_stopped_at_the_output_limit_counts_as_answered_and_the_refusal_says_why()
    {
        using var h = new SessionHarness();
        h.Provider.Text("half an answer", finish: "length");
        using var session = h.NewSession("plan"); // onOutputLimit: stop
        await session.RunAsync("question", CancellationToken.None);

        Assert.False(session.CanContinue);
        var refusal = Assert.Throws<SessionException>(() => new SessionController(session).Execute(new ContinueRun()));
        Assert.Contains("output limit", refusal.Message);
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
