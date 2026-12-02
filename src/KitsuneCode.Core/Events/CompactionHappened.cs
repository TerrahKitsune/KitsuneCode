namespace KitsuneCode.Core.Events;

public sealed record CompactionHappened(string Trigger, string Summary) : RunEvent;
