using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Events;

public sealed record UsageReported(UsageRecord Usage) : RunEvent;
