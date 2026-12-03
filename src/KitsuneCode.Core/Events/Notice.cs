namespace KitsuneCode.Core.Events;

/// <summary>Something the user should see that isn't part of the conversation (agent switched, hook failed).</summary>
public sealed record Notice(string Message) : SessionEvent
{
    public override EventType Type => EventType.Notice;
}
