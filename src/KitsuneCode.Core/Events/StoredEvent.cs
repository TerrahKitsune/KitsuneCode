namespace KitsuneCode.Core.Events;

/// <summary>An event that belongs to a stored message: it adds to the conversation, live and in a replay alike.</summary>
public abstract record StoredEvent : SessionEvent
{
    public StoredMessage? Stored { get; init; }
}
