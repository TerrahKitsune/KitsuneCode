namespace KitsuneCode.Core.Providers;

/// <summary>
/// The loaded model's name (the GGUF file name), whether it takes images, the context per slot, the slot count, its reasoning levels, the output
/// limit and the reasoning format (llama.cpp's <c>reasoning_format</c>); null for what the server doesn't say.
/// </summary>
public sealed record LoadedModelInfo(
    string? Name,
    bool? Vision,
    int? ContextWindow = null,
    int? Slots = null,
    IReadOnlyList<string>? ReasoningLevels = null,
    int? MaxOutputTokens = null,
    string? ReasoningFormat = null);
