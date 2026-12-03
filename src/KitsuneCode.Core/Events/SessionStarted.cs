namespace KitsuneCode.Core.Events;

public sealed record SessionStarted(string Id, string Agent, string Model, bool Resumed) : SessionEvent
{
    public override EventType Type => EventType.Session;
}
