namespace KitsuneCode.Core.Events;

public sealed record ReasoningDelta(string Text) : StoredEvent
{
    public override EventType Type => EventType.Reasoning;
}
