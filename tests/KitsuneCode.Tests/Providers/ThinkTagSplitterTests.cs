using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Providers;

public class ThinkTagSplitterTests
{
    static (string Reasoning, string Text) Split(params string[] chunks)
    {
        var splitter = new ThinkTagSplitter();
        var events = chunks.SelectMany(splitter.Feed).Concat(splitter.Flush()).ToList();
        return (string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text)), string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
    }

    [Fact]
    public void Splits_tags_across_chunks() =>
        Assert.Equal(("a b", "x<y z"), Split("<", "think>a ", "b</th", "ink>x<y", " z"));

    [Fact]
    public void Text_without_tags_passes_through() => Assert.Equal(("", "plain <b>text</b>"), Split("plain <b>", "text</b>"));

    [Fact]
    public void A_dangling_partial_tag_is_flushed_as_text() => Assert.Equal(("", "end <thi"), Split("end <thi"));
}
