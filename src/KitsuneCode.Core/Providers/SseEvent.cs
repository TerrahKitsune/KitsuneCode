namespace KitsuneCode.Core.Providers;

/// <summary>A server-sent event's joined <c>data:</c> lines.</summary>
public sealed record SseEvent(string Data);
