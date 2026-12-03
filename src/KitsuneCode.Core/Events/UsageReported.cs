using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Events;

public sealed record UsageReported(UsageRecord Usage) : SessionEvent
{
    public override EventType Type => EventType.Usage;
}
