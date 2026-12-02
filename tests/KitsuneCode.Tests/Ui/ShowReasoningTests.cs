using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Ui;

/// <summary>An agent's <c>showReasoning</c>: the latest reasoning block is the open one.</summary>
public class ShowReasoningTests
{
    private static readonly JsonElement NoInput = JsonDocument.Parse("{}").RootElement;

    [Fact]
    public void A_new_reasoning_block_starts_open_and_closes_the_earlier_ones()
    {
        var blocks = new List<Block>();
        var builder = new TranscriptBuilder(blocks) { ShowReasoning = () => true };

        builder.Apply(new ReasoningDelta("first"));
        builder.Apply(new ReasoningDelta(" thought"));
        Assert.True(Reasoning(blocks).Single().Expanded);
        Assert.Equal("first thought", Reasoning(blocks).Single().Body.ToString());

        builder.Apply(new ToolStarted("c1", "press", NoInput));
        builder.Apply(new ToolFinished("c1", "press", "ok", string.Empty, false, 1));
        Assert.True(Reasoning(blocks).Single().Expanded); // still the latest reasoning
        Assert.False(blocks.Single(b => b.Kind == BlockKind.Tool).Expanded);

        builder.Apply(new ReasoningDelta("second"));
        Assert.Equal([false, true], Reasoning(blocks).Select(b => b.Expanded));
    }

    [Fact]
    public void Without_the_setting_reasoning_blocks_start_closed_and_open_ones_are_left_alone()
    {
        var blocks = new List<Block>();
        var builder = new TranscriptBuilder(blocks);

        builder.Apply(new ReasoningDelta("first"));
        Assert.False(blocks[0].Expanded);
        blocks[0].Expanded = true;
        builder.Apply(new TextDelta("answer"));
        builder.Apply(new ReasoningDelta("second"));

        Assert.Equal([true, false], Reasoning(blocks).Select(b => b.Expanded));
    }

    [Fact]
    public void The_agent_file_takes_showReasoning_and_it_is_off_when_not_written()
    {
        using var dir = new TempDir();
        dir.File("agents/shown.json", """{ "name": "shown", "showReasoning": true }""");
        dir.File("agents/plain.json", """{ "name": "plain" }""");
        var loaded = ConfigLoader.Load(new KitsunePaths(dir.Path));

        Assert.True(loaded.Agents["shown"].ShowReasoning);
        Assert.False(loaded.Agents["plain"].ShowReasoning);
    }

    private static List<Block> Reasoning(List<Block> blocks) => [.. blocks.Where(b => b.Kind == BlockKind.Reasoning)];
}
