namespace KitsuneCode.Core.Events;

public sealed record RunTotals(int Steps, int ToolCalls, long PromptTokens, long CachedTokens, long OutputTokens, long? ReasoningTokens, long Ms);
