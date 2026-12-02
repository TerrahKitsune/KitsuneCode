namespace KitsuneCode.Core.Events;

public sealed record TextDelta(string Text) : RunEvent;
