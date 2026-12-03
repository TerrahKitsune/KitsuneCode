using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>Messages sent during a run join the conversation at the next step boundary.</summary>
public class SteeringTests
{
    [Fact]
    public async Task A_message_queued_during_a_tool_call_reaches_the_next_request_after_the_tool_results()
    {
        using var h = new SessionHarness();
        AgentSession? session = null;
        h.Tools.Add(new QueueingTool(() => session!.QueueMessage("also list the files")));
        h.Provider.ToolCall("queue", "{}").Text("done");
        session = h.NewSession();
        using (session)
        {
            var result = await session.RunAsync("go", CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            var second = h.Provider.Requests[1].Messages;
            Assert.Equal([Role.User, Role.Assistant, Role.User], second.Select(m => m.Role));
            Assert.Equal("queued", second[1].ToolCalls.Single().Output);
            Assert.Equal("also list the files", second[2].Text);
            Assert.False(second[2].Synthetic);
            Assert.Equal("also list the files", Assert.Single(h.Sink.Of<QueuedMessageSent>()).Text);
            Assert.Equal(["go", "also list the files"], h.Store.Messages(session.Id).Where(m => m.Role == Role.User).Select(m => m.Text));
            Assert.False(session.HasQueued);
        }
    }

    [Fact]
    public async Task Several_queued_messages_go_in_order()
    {
        using var h = new SessionHarness();
        AgentSession? session = null;
        h.Tools.Add(new QueueingTool(() =>
        {
            session!.QueueMessage("one");
            session.QueueMessage("two");
        }));
        h.Provider.ToolCall("queue", "{}").Text("done");
        session = h.NewSession();
        using (session)
        {
            await session.RunAsync("go", CancellationToken.None);
            Assert.Equal(["go", "one", "two"], h.Provider.Requests[1].Messages.Where(m => m.Role == Role.User).Select(m => m.Text));
        }
    }

    [Fact]
    public async Task A_message_queued_while_the_final_reply_streams_is_answered_in_the_same_run()
    {
        using var h = new SessionHarness();
        AgentSession? session = null;
        var sink = new OnFirstText(() => session!.QueueMessage("one more thing"));
        h.Provider.Text("first answer").Text("second answer");
        session = AgentSession.Create(h.Services(), sink, h.Folder, null, null);
        using (session)
        {
            var result = await session.RunAsync("go", CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(2, h.Provider.Requests.Count);
            Assert.Equal([Role.User, Role.Assistant, Role.User], h.Provider.Requests[1].Messages.Select(m => m.Role));
            Assert.Equal("one more thing", h.Provider.Requests[1].Messages[2].Text);
        }
    }

    [Fact]
    public async Task A_message_is_refused_once_the_run_is_past_its_last_step_and_accepted_again_in_the_next_run()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b");
        using var session = h.NewSession();
        Assert.True(session.TryQueueMessage("before any run"));
        session.UnqueueAll();
        await session.RunAsync("first", CancellationToken.None);
        Assert.False(session.TryQueueMessage("too late"));
        Assert.False(session.HasQueued);

        var second = session.RunAsync("second", CancellationToken.None);
        await second;
        Assert.False(session.TryQueueMessage("too late again"));
    }

    [Fact]
    public async Task A_message_queued_while_the_run_is_going_is_accepted_and_answered()
    {
        using var h = new SessionHarness();
        AgentSession? session = null;
        h.Tools.Add(new QueueingTool(() => Assert.True(session!.TryQueueMessage("also list the files"))));
        h.Provider.ToolCall("queue", "{}").Text("done");
        using var _ = session = h.NewSession();
        await session.RunAsync("go", CancellationToken.None);
        Assert.Contains(h.Provider.Requests[1].Messages, m => m.Text == "also list the files");
    }

    [Fact]
    public void Queued_messages_can_be_taken_back_newest_oldest_or_all()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        foreach (var text in new[] { "a", "b", "c", "d" })
        {
            session.QueueMessage(text);
        }

        Assert.Equal("d", session.UnqueueNewest()!.Text);
        Assert.Equal("a", session.UnqueueOldest()!.Text);
        Assert.Equal(["b", "c"], session.UnqueueAll().Select(q => q.Text));
        Assert.False(session.HasQueued);
        Assert.Null(session.UnqueueNewest());
        Assert.Null(session.UnqueueOldest());
    }

    [Fact]
    public void The_transcript_marks_a_queued_message_until_it_joins_and_can_drop_it()
    {
        var blocks = new List<Block>();
        var builder = new TranscriptBuilder(blocks);
        builder.User("now");
        builder.User("later", queued: true);
        builder.User("later", queued: true);
        Assert.Equal([string.Empty, "queued", "queued"], blocks.Select(b => b.Status));
        Assert.True(builder.Apply(new QueuedMessageSent("later")));
        Assert.Equal([string.Empty, string.Empty, "queued"], blocks.Select(b => b.Status));
        builder.RemoveQueued("later");
        Assert.Equal(2, blocks.Count);

        // One that was never drawn as queued (sent while a dialog was open) is drawn when it joins.
        Assert.True(builder.Apply(new QueuedMessageSent("not queued")));
        Assert.Equal(("User", "not queued", string.Empty), (blocks[^1].Kind.ToString(), blocks[^1].Body.ToString(), blocks[^1].Status));
    }

    [Fact]
    public async Task User_prompts_of_a_folder_come_back_newest_first_without_synthetic_messages()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b").Text("c").Text("d");
        using (var first = h.NewSession())
        {
            await first.RunAsync("one", CancellationToken.None);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        using (var second = h.NewSession())
        {
            await second.RunAsync("two", CancellationToken.None);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await second.RunAsync("note", CancellationToken.None, synthetic: true);
        }
        string other = Directory.CreateDirectory(Path.Combine(h.Dir, "other")).FullName;
        using (var elsewhere = AgentSession.Create(h.Services(), h.Sink, other, null, null))
        {
            await elsewhere.RunAsync("three", CancellationToken.None);
        }

        Assert.Equal(["two", "one"], h.Store.UserPrompts(h.Folder, 10));
        Assert.Equal(["two"], h.Store.UserPrompts(h.Folder, 1));
        Assert.Equal(["three"], h.Store.UserPrompts(other, 10));
    }

    private sealed class QueueingTool(Action action) : ITool
    {
        public string Name => "queue";
        public string Description => "Queues a message while it runs.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            action();
            return Task.FromResult(new ToolResult("queued"));
        }
    }

    private sealed class OnFirstText(Action action) : IRunEventSink
    {
        private bool _done;

        public void Emit(SessionEvent e)
        {
            if (e is TextDelta && !_done)
            {
                _done = true;
                action();
            }
        }
    }
}
