using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Providers;

public class ThinkTagSplitterTests
{
    [Fact]
    public void Splits_tags_across_chunks() =>
        Assert.Equal(("a b", "x<y z"), Split("<", "think>a ", "b</th", "ink>x<y", " z"));

    [Fact]
    public void Text_without_tags_passes_through() => Assert.Equal((string.Empty, "plain <b>text</b>"), Split("plain <b>", "text</b>"));

    [Fact]
    public void A_dangling_partial_tag_is_flushed_as_text() => Assert.Equal((string.Empty, "end <thi"), Split("end <thi"));

    [Fact]
    public void A_think_tag_after_the_reasoning_has_closed_or_the_answer_has_begun_is_part_of_the_answer()
    {
        static string Text(params string[] chunks)
        {
            var splitter = new ThinkTagSplitter();
            var events = chunks.SelectMany(splitter.Feed).Concat(splitter.Flush()).ToList();
            return string.Concat(events.OfType<TextChunk>().Select(e => e.Text));
        }

        Assert.Equal("Use the <think> tag for that.", Text("Use the <think> tag ", "for that."));
        Assert.Equal("answer <think>x</think> more", Text("<think>reasoning</think>answer <think>x</think> more"));
    }

    private static (string Reasoning, string Text) Split(params string[] chunks)
    {
        var splitter = new ThinkTagSplitter();
        var events = chunks.SelectMany(splitter.Feed).Concat(splitter.Flush()).ToList();
        return (string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text)), string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
    }
}
