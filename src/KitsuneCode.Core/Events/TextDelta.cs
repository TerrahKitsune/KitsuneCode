namespace KitsuneCode.Core.Events;

public sealed record TextDelta(string Text) : StoredEvent
{
    public override EventType Type => EventType.Text;
}
