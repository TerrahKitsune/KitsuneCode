namespace KitsuneCode.Core.Events;

/// <summary>A provider or infrastructure problem. Retryable ones are followed by another attempt.</summary>
public sealed record RunError(string Message, bool Retryable) : RunEvent;
