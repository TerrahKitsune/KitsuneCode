namespace KitsuneCode.Core.Control;

/// <summary>
/// How to follow a session's events: <paramref name="From"/> a message id the caller has everything up to (the events after it come first, never more than the
/// last <paramref name="Last"/> messages), <paramref name="UntilDone"/> to end where a wait ends within <paramref name="Timeout"/>.
/// </summary>
public sealed record FollowOptions(string? From = null, int? Last = null, bool UntilDone = false, TimeSpan? Timeout = null);
