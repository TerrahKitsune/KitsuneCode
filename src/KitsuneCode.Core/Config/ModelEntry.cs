namespace KitsuneCode.Core.Config;

/// <summary>What a model entry in a provider file holds. Only what is given is written: the rest stays unset, so kc goes on detecting it.</summary>
public sealed record ModelEntry(
    string Id,
    string? Name = null,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    bool? Vision = null,
    IReadOnlyList<string>? ReasoningLevels = null,
    string? ReasoningEffort = null,
    bool Disabled = false);
