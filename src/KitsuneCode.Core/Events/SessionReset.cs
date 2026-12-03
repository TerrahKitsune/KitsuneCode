namespace KitsuneCode.Core.Events;

/// <summary>
/// The first line of a catch-up that does not join onto what the client has: drop everything and take what follows as the history.
/// It is made by the replay, not by a running session, so it has no <see cref="SessionEvent.EventId"/>.
/// </summary>
public sealed record SessionReset : SessionEvent
{
    public override EventType Type => EventType.Reset;
}
