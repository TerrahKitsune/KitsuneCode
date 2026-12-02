namespace KitsuneCode.Core.Config;

/// <summary>What an opencode file holds: the providers kc can use, and a note for each it can't.</summary>
public sealed record OpencodeImportPlan(IReadOnlyList<ImportedProvider> Providers, IReadOnlyList<string> Skipped);
