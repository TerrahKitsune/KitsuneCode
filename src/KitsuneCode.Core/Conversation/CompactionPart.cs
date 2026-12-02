namespace KitsuneCode.Core.Conversation;

/// <summary>
/// A compaction marker. From here on, the model sees the system prompt, <see cref="Summary"/> and the messages from
/// <see cref="KeepFromSeq"/> on. Nothing before it is deleted.
/// </summary>
public sealed class CompactionPart : Part
{
    public string Summary { get; set; } = string.Empty;
    public string Trigger { get; set; } = "manual";
    public int KeepFromSeq { get; set; }

    /// <summary>Set when the compaction cut inside a turn: the turn's own prompt (this message) is kept verbatim after the summary.</summary>
    public int? PromptSeq { get; set; }
}
