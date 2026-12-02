namespace KitsuneCode.Core.Agent;

/// <summary>What a console command did: a short text for the user, and for <c>undo</c> the turn it took back.</summary>
public sealed record CommandResult(string Text, UndoneTurn? Undone = null);
