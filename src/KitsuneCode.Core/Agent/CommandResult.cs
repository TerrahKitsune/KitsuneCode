namespace KitsuneCode.Core.Agent;

/// <summary>
/// What a console command did: a short text for the user, for <c>undo</c> the turn it took back, and for a command that
/// started a run (or joined the running turn) how it was delivered, <c>started</c> or <c>queued</c>.
/// </summary>
public sealed record CommandResult(string Text, UndoneTurn? Undone = null, string? Delivery = null);
