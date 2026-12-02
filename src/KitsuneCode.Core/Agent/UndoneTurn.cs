namespace KitsuneCode.Core.Agent;

/// <summary>A turn taken back by <c>/undo</c>: the prompt to put back in the input box, and the files its tools changed.</summary>
public sealed record UndoneTurn(string Prompt, IReadOnlyList<string> ChangedFiles);
