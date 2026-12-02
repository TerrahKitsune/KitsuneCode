namespace KitsuneCode.Core.Events;

public sealed record LimitHit(string Limit) : RunEvent;
