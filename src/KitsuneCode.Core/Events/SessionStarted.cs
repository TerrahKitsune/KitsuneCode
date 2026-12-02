namespace KitsuneCode.Core.Events;

public sealed record SessionStarted(string Id, string Agent, string Model, bool Resumed) : RunEvent;
