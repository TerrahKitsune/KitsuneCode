using System.Text;

namespace KitsuneCode.Cli.Ui;

/// <summary>One block of the transcript. Reasoning, tool and compaction blocks collapse to their header line.</summary>
internal sealed class Block(BlockKind kind, string title = "")
{
    public BlockKind Kind { get; } = kind;
    public string Title { get; set; } = title;
    public StringBuilder Body { get; } = new();
    public bool Expanded { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? CallId { get; init; }

    /// <summary>The steps and tool calls of each task of a running <c>subagent</c> call, by task number, and whether the task has finished.</summary>
    public SortedDictionary<int, (int Steps, int ToolCalls, bool Done)> Tasks { get; } = [];
    public bool Collapsible => Kind is BlockKind.Reasoning or BlockKind.Tool or BlockKind.Compaction;
}
