namespace KitsuneCode.Core.Agent;

/// <summary>A turn taken back by <c>/undo</c>: the prompt to put back in the input box, and the files its tools changed.</summary>
public sealed record UndoneTurn(string Prompt, IReadOnlyList<string> ChangedFiles)
{
    /// <summary>The sentence that names the changed files (with its leading space), or nothing when there are none.</summary>
    public string ChangedFilesNote => ChangedFiles.Count == 0 ? string.Empty : $" Files it changed with write/edit: {string.Join(", ", ChangedFiles)}.";
}
