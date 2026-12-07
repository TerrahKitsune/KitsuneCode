namespace KitsuneCode.Core.Agent;

/// <summary>Reviews the session's work against <paramref name="Text"/> (<c>/review</c>), as a run: one at a time, cancellable.</summary>
public sealed record ReviewNow(string Text) : SessionCommand;
