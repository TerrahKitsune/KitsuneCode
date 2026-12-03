namespace KitsuneCode.Core.Events;

public sealed record LimitHit(string Limit) : SessionEvent
{
    public override EventType Type => EventType.Limit;
}
