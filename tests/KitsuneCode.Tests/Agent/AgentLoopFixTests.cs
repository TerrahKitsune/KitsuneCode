using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>How a run ends and what it leaves behind when something other than the happy path happens inside it.</summary>
public class AgentLoopFixTests
{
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
    public async Task A_call_that_ran_keeps_its_result_when_saving_it_failed_and_later_calls_are_still_finished()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new EchoTool());
        var usage = new KitsuneCode.Core.Providers.ProviderUsage(100, 10, 5, null, null, null);
        h.Provider.Reply(
            new KitsuneCode.Core.Providers.ToolCallBegun(0, "c1", "echo"),
            new KitsuneCode.Core.Providers.ToolCallArguments(0, "{}"),
            new KitsuneCode.Core.Providers.ToolCallBegun(1, "c2", "echo"),
            new KitsuneCode.Core.Providers.ToolCallArguments(1, "{}"),
            new KitsuneCode.Core.Providers.CallFinished("tool_calls", usage));
        using var session = AgentSession.Create(h.Services(), new FailingOnFinishSink(h.Sink), h.Folder, null, null);

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("error", result.Finish);
        var calls = h.Store.Messages(session.Id).Single(m => m.Role == Role.Assistant).ToolCalls.ToList();
        Assert.Equal(("echo", ToolStatus.Ok), (calls[0].Output, calls[0].Status));
        Assert.DoesNotContain(calls, c => c.Status == ToolStatus.Running);
    }

    [Fact]
    public async Task Messages_a_cancelled_turn_never_reached_are_not_sent_with_the_next_prompt()
    {
        using var h = new SessionHarness();
        h.Provider.Hang().Text("second answer");
        using var session = h.NewSession();
        using var cancel = new CancellationTokenSource();
        var first = session.RunAsync("first", cancel.Token);
        await Wait.UntilAsync(() => !(h.Provider.Requests.Count == 0), TestContext.Current.CancellationToken);
        session.QueueMessage("steer that was never read");
        await cancel.CancelAsync();
        Assert.Equal("cancelled", (await first).Finish);

        await session.RunAsync("second", CancellationToken.None);
        Assert.False(session.HasQueued);
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("1 queued message"));
        Assert.DoesNotContain(h.Provider.Requests[1].Messages, m => m.Text.Contains("steer that was never read"));
    }

    private sealed class EchoTool : ITool
    {
        public string Name => "echo";
        public string Description => "Echoes.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(new ToolResult("echo"));
    }

    /// <summary>A sink that throws for one kind of event, like a front end that fails in the middle of a step.</summary>
    private sealed class ThrowingSink(IRunEventSink inner) : IRunEventSink
    {
        public void Emit(SessionEvent e)
        {
            if (e is ToolStarted)
            {
                throw new InvalidOperationException("the front end broke");
            }

            inner.Emit(e);
        }
    }

    /// <summary>A sink that fails whenever a tool call is reported finished, as a store that fails to save the result would.</summary>
    private sealed class FailingOnFinishSink(IRunEventSink inner) : IRunEventSink
    {
        public void Emit(SessionEvent e)
        {
            if (e is ToolFinished)
            {
                throw new InvalidOperationException("the result could not be saved");
            }

            inner.Emit(e);
        }
    }
}
