using KitsuneCode.Core.Control;

namespace KitsuneCode.Core.Events;

/// <summary>The session started waiting for the user to answer something: what the pending request returns for it. Live only.</summary>
public sealed record PendingOpened(PendingInfo Info) : SessionEvent
{
    public override EventType Type => EventType.Pending;
}
