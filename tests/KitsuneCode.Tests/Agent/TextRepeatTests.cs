using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Agent;

/// <summary>A reply that says the same passage over and over is stopped while it streams, and the model is asked once more.</summary>
public class TextRepeatTests
{
    private const string Passage = "I should check the file first, then decide what to change in it. ";
    private const string Note = "Your last reply was stopped because it repeated the same passage over and over. Do not repeat it. Carry on with the task from where you were.";

    [Theory]
    [InlineData(64, 3, 64)]
    [InlineData(700, 3, 700)]
    [InlineData(1, 3, 1)]
    [InlineData(4000, 3, 4000)]
    public void A_text_that_ends_with_one_passage_over_and_over_is_a_loop(int passageLength, int repeats, int found)
    {
        string passage = Distinct(passageLength);
        string text = "Some thoughts before the loop. " + Repeated(passage, Math.Max(repeats * passageLength, RepeatedTail.MinSpan));

        Assert.Equal(found, RepeatedTail.PassageLength(text, repeats));
    }

    [Fact]
    public void Repeats_shorter_than_the_least_span_or_fewer_than_asked_for_are_not_a_loop()
    {
        string shortPassage = Distinct(64);
        string longPassage = Distinct(1500);

        Assert.Equal(0, RepeatedTail.PassageLength(Distinct(3000) + Repeated(shortPassage, RepeatedTail.MinSpan - 64), 3));
        Assert.Equal(0, RepeatedTail.PassageLength(Distinct(3000) + longPassage + longPassage, 3));
        Assert.Equal(1500, RepeatedTail.PassageLength(Distinct(3000) + longPassage + longPassage, 2));
    }

    [Fact]
    public void Rows_that_differ_a_little_are_not_a_loop()
    {
        string table = string.Concat(Enumerable.Range(0, 200).Select(i => $"| item {i} | pending | no notes yet |\n"));

        Assert.Equal(0, RepeatedTail.PassageLength(table, 3));
    }

    [Fact]
    public async Task Looping_reasoning_is_stopped_and_the_model_is_asked_again_without_it()
    {
        using var h = WithAgent(string.Empty);
        h.Provider.Reply(Looping(new ReasoningChunk("Let me think. "), chunk => new ReasoningChunk(chunk))).Text("done");
        using var session = h.NewSession("looper");

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        var second = h.Provider.Requests[1].Messages;
        Assert.Equal(["go", Note], second.Select(m => m.Text));
        Assert.True(second[^1].Synthetic);
        Assert.DoesNotContain(second, m => m.Parts.OfType<ReasoningPart>().Any());

        var stopped = h.Store.Messages(session.Id).Single(m => m.State == MessageState.Incomplete);
        Assert.Contains("said the same", stopped.Error);
        Assert.True(stopped.Parts.OfType<ReasoningPart>().Single().Text.Length < 4 * RepeatedTail.MinSpan, "stopped soon after the loop showed");
        Assert.Contains(h.Sink.Of<Notice>(), n => n.Message.Contains("Asking the model again"));
    }

    [Fact]
    public async Task A_looping_answer_is_stopped_too()
    {
        using var h = WithAgent(string.Empty);
        h.Provider.Reply(Looping(new TextChunk("Here is the answer. "), chunk => new TextChunk(chunk))).Text("done");
        using var session = h.NewSession("looper");

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Equal(["go", Note], h.Provider.Requests[1].Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task A_second_loop_right_after_ends_the_run_as_a_limit_and_a_good_reply_starts_the_count_over()
    {
        using var h = WithAgent(string.Empty);
        h.Provider.Reply(Looping(new ReasoningChunk("a "), chunk => new ReasoningChunk(chunk)));
        h.Provider.Reply(Looping(new ReasoningChunk("b "), chunk => new ReasoningChunk(chunk)));
        using var session = h.NewSession("looper");

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("limit", result.Finish);
        Assert.Equal(2, h.Provider.Requests.Count);
        Assert.Contains(h.Sink.Of<LimitHit>(), l => l.Limit == "textRepeatLimit");

        h.Provider.Reply(Looping(new ReasoningChunk("c "), chunk => new ReasoningChunk(chunk))).Text("done");
        Assert.Equal("stop", (await session.RunAsync("again", CancellationToken.None)).Finish);
    }

    [Fact]
    public async Task Zero_turns_the_guard_off()
    {
        using var h = WithAgent(""", "textRepeatLimit": 0""");
        h.Provider.Reply(Looping(new TextChunk("Here. "), chunk => new TextChunk(chunk)));
        using var session = h.NewSession("looper");

        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        Assert.Single(h.Provider.Requests);
    }

    private static SessionHarness WithAgent(string settings) => new(paths =>
        File.WriteAllText(Path.Combine(paths.AgentsDir, "looper.json"), $$"""{ "name": "looper", "systemPrompt": "p", "environment": false {{settings}} }"""));

    /// <summary>A reply that starts with <paramref name="first"/> and then says one passage far more often than any limit allows, a little at a time.</summary>
    private static ProviderEvent[] Looping(ProviderEvent first, Func<string, ProviderEvent> chunk) =>
    [
        first,
        .. Enumerable.Repeat(Passage, 1000).Select(chunk),
        new CallFinished("stop", new ProviderUsage(100, 0, 512, null, null, null)),
    ];

    private static string Repeated(string passage, int length) =>
        string.Concat(Enumerable.Repeat(passage, (length / passage.Length) + 1))[..(((length / passage.Length) + 1) * passage.Length)];

    /// <summary>Text of the given length in which no stretch comes twice.</summary>
    private static string Distinct(int length)
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; text.Length < length; i++)
        {
            text.Append(i).Append(' ');
        }

        return text.ToString(0, length);
    }
}
