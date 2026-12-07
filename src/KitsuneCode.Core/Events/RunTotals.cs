namespace KitsuneCode.Core.Events;

public sealed record RunTotals(int Steps, int ToolCalls, long PromptTokens, long CachedTokens, long OutputTokens, long? ReasoningTokens, long Ms)
{
    /// <summary>The totals of two runs together, as one run that did both.</summary>
    public RunTotals Plus(RunTotals other) => new(
        Steps + other.Steps,
        ToolCalls + other.ToolCalls,
        PromptTokens + other.PromptTokens,
        CachedTokens + other.CachedTokens,
        OutputTokens + other.OutputTokens,
        ReasoningTokens is null && other.ReasoningTokens is null ? null : (ReasoningTokens ?? 0) + (other.ReasoningTokens ?? 0),
        Ms + other.Ms);
}
