namespace KitsuneCode.Core.Events;

/// <summary>The last event of a stream: this process no longer hosts the session. Live only.</summary>
public sealed record SessionClosed : SessionEvent
{
    public override EventType Type => EventType.Closed;
}
