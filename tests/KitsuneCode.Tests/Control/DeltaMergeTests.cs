using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>Text and reasoning that arrive a little at a time go out as fewer events, with nothing lost and nothing out of order.</summary>
public class DeltaMergeTests
{
    // Long enough that only another event, never the clock, sends what is held.
    private static readonly TimeSpan NeverInATest = TimeSpan.FromMinutes(5);

    private static readonly StoredMessage First = new("msg_1", 1, "build", "llama/local", null);

    private static readonly StoredMessage Second = new("msg_2", 2, "build", "llama/local", null);

    [Fact]
    public void The_first_piece_goes_out_at_once_and_the_following_ones_as_one_event_before_whatever_comes_next()
    {
        var sink = new RecordingSink();
        var events = new EventBroadcaster(sink, NeverInATest);
        var second = Text(First, "b");

        events.Emit(Text(First, "a"));
        events.Emit(second);
        events.Emit(Text(First, "c"));
        Assert.Equal(["a"], Texts(sink));
        events.Emit(new Notice("other"));

        Assert.Equal(["a", "bc", "other"], Texts(sink));
        Assert.Equal([1, 2, 3], sink.Events.Select(e => e.EventId));
        Assert.Equal(second.Ts, sink.Events[1].Ts);
        Assert.Equal(First, ((TextDelta)sink.Events[1]).Stored);
    }

    [Fact]
    public void Reasoning_and_text_and_two_messages_are_never_joined()
    {
        var sink = new RecordingSink();
        var events = new EventBroadcaster(sink, NeverInATest);

        events.Emit(Reasoning(First, "think"));
        events.Emit(Reasoning(First, "ing"));
        events.Emit(Text(First, "an"));
        events.Emit(Text(First, "swer"));
        events.Emit(Text(Second, "next"));
        events.Emit(new Notice("end"));

        Assert.Equal(["think", "ing", "an", "swer", "next", "end"], Texts(sink));
        Assert.Equal(
            [EventType.Reasoning, EventType.Reasoning, EventType.Text, EventType.Text, EventType.Text, EventType.Notice],
            sink.Events.Select(e => e.Type));
    }

    [Fact]
    public async Task Held_pieces_go_out_when_the_window_is_up_without_anything_else_arriving()
    {
        var sink = new RecordingSink();
        var events = new EventBroadcaster(sink, TimeSpan.FromMilliseconds(50));

        events.Emit(Text(First, "a"));
        events.Emit(Text(First, "b"));
        events.Emit(Text(First, "c"));
        for (int i = 0; i < 200 && sink.Of<TextDelta>().Count() < 2; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.Equal(["a", "bc"], Texts(sink));
    }

    [Fact]
    public void Whoever_joins_gets_no_piece_that_was_held_before_it_joined()
    {
        var sink = new RecordingSink();
        var events = new EventBroadcaster(sink, NeverInATest);
        var heard = new List<SessionEvent>();
        events.Emit(Text(First, "a"));
        events.Emit(Text(First, "b"));

        using var subscription = events.Subscribe(heard.Add);
        events.Emit(Text(First, "c"));
        events.Emit(new Notice("end"));

        Assert.Equal(["a", "b", "c", "end"], Texts(sink));
        Assert.Equal(["c", "end"], heard.Select(TextOf));
    }

    [Fact]
    public void A_window_of_zero_sends_every_piece_on_its_own()
    {
        var sink = new RecordingSink();
        var events = new EventBroadcaster(sink, TimeSpan.Zero);

        events.Emit(Text(First, "a"));
        events.Emit(Text(First, "b"));
        events.Emit(Text(First, "c"));

        Assert.Equal(["a", "b", "c"], Texts(sink));
    }

    private static TextDelta Text(StoredMessage message, string text) => new(text) { Stored = message };

    private static ReasoningDelta Reasoning(StoredMessage message, string text) => new(text) { Stored = message };

    private static List<string> Texts(RecordingSink sink)
    {
        lock (sink.Events)
        {
            return [.. sink.Events.Select(TextOf)];
        }
    }

    private static string TextOf(SessionEvent e) => e switch
    {
        TextDelta text => text.Text,
        ReasoningDelta reasoning => reasoning.Text,
        Notice notice => notice.Message,
        _ => e.Type.ToString(),
    };
}
