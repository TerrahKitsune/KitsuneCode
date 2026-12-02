namespace KitsuneCode.Core.Config;

/// <summary>What importing one provider did.</summary>
public sealed record OpencodeImportResult(IReadOnlyList<string> Added);
