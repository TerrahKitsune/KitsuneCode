namespace KitsuneCode.Core.Agent;

/// <summary>The turn <c>/undo</c> would take back, for its confirmation: the prompt, and the messages that go with it, the prompt included (0 for a prompt that was never stored).</summary>
public sealed record TurnToUndo(string Prompt, int MessageCount);
