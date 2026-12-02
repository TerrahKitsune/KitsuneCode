namespace KitsuneCode.Core.Config;

public sealed class CompactionConfig
{
    public double? At { get; set; }
    public int KeepTurns { get; set; } = 2;

    /// <summary>Steps (model calls with their tool calls) kept verbatim when compacting inside a turn; the older ones are summarized.</summary>
    public int KeepSteps { get; set; } = 6;
    public string? Prompt { get; set; }
    public string? PromptFile { get; set; }
}
