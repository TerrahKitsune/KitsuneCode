namespace KitsuneCode.Core.Events;

/// <summary>A message sent during the run joined the conversation (it stops being "queued" on screen).</summary>
public sealed record QueuedMessageSent(string Text) : SessionEvent
{
    public override EventType Type => EventType.QueuedSent;
}
