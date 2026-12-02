namespace KitsuneCode.Core.Providers;

/// <summary>The ids a provider lists with what it says about each, or why it didn't.</summary>
public sealed record ModelList(IReadOnlyList<string>? Ids, string? Problem, IReadOnlyDictionary<string, ListedModel>? Details = null);
