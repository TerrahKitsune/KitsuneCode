namespace KitsuneCode.Core.Providers;

/// <summary>What a provider's list says about one model; a value is null when the list has no such field.</summary>
public sealed record ListedModel(int? ContextWindow, int? MaxOutputTokens, bool? Vision, IReadOnlyList<string>? ReasoningLevels = null, string? DefaultLevel = null);
