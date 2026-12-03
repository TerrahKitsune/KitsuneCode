namespace KitsuneCode.Core.Events;

/// <summary>Pending input was answered, or dropped because the run ended. Live only.</summary>
public sealed record PendingAnswered(string Id) : SessionEvent
{
    public override EventType Type => EventType.Answered;
}
