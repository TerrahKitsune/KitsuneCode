namespace KitsuneCode.Core.Events;

/// <summary>A compaction marker. From <paramref name="KeepFromSeq"/> on the model sees the messages as they were; before it only the summary.</summary>
public sealed record CompactionHappened(string Trigger, string Summary, int KeepFromSeq, int? PromptSeq) : StoredEvent
{
    public override EventType Type => EventType.Compaction;
}
