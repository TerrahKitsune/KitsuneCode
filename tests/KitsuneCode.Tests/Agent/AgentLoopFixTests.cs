using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>How a run ends and what it leaves behind when something other than the happy path happens inside it.</summary>
public class AgentLoopFixTests
{
    sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(new ToolResult("echo"));
    }

    /// <summary>A sink that throws for one kind of event, like a front end that fails in the middle of a step.</summary>
    sealed class ThrowingSink(IRunEventSink inner) : IRunEventSink
    {
        public void Emit(RunEvent e)
        {
            if (e is ToolStarted) throw new InvalidOperationException("the front end broke");
            inner.Emit(e);
        }
    }

    [Fact]
    public async Task A_failure_inside_a_step_leaves_no_tool_call_running_in_a_complete_message()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        h.Provider.ToolCall("echo", """{"text":"a"}""");
        using var session = AgentSession.Create(h.Services(), new ThrowingSink(h.Sink), h.Folder, null, null);

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("error", result.Finish);
        var reply = h.Store.Messages(session.Id).Single(m => m.Role == Role.Assistant);
        Assert.DoesNotContain(reply.ToolCalls, c => c.Status == ToolStatus.Running);
        Assert.Contains("the front end broke", reply.ToolCalls.Single().Output);
    }

    [Fact]
    public async Task Messages_a_cancelled_turn_never_reached_are_not_sent_with_the_next_prompt()
    {
        using var h = new SessionHarness();
        h.Provider.Hang().Text("second answer");
        using var session = h.NewSession();
        using var cancel = new CancellationTokenSource();
        var first = session.RunAsync("first", cancel.Token);
        for (int i = 0; i < 400 && h.Provider.Requests.Count == 0; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        session.QueueMessage("steer that was never read");
        await cancel.CancelAsync();
        Assert.Equal("cancelled", (await first).Finish);

        Assert.False(session.HasQueued);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("1 queued message"));
        await session.RunAsync("second", CancellationToken.None);
        Assert.DoesNotContain(h.Provider.Requests[1].Messages, m => m.Text.Contains("steer that was never read"));
    }
}
