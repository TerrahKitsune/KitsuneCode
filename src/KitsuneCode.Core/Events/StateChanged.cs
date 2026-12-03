using KitsuneCode.Core.Control;

namespace KitsuneCode.Core.Events;

/// <summary>Something the status shows changed (settings, tools on offer, running or idle): the status as it now stands, the object the status request returns. Live only.</summary>
public sealed record StateChanged(SessionStatus Status) : SessionEvent
{
    public override EventType Type => EventType.State;
}
