namespace KitsuneCode.Core.Agent;

/// <summary>What one task of a <c>subagent</c> call came to: its answer, and what went wrong when it did not finish.</summary>
/// <param name="Task">The task's number in the call, from 1.</param>
/// <param name="Answer">The last answer the sub-agent wrote, if it wrote one.</param>
/// <param name="Problem">Why it did not finish; null when it did.</param>
public sealed record SubAgentOutcome(int Task, string? Answer, string? Problem);
