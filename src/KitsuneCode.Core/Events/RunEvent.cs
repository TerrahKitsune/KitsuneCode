using System.Text.Json;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Events;

/// <summary>
/// What a session reports while it runs. The full-screen view draws these; headless mode writes each as one JSON line.
/// </summary>
public abstract record RunEvent
{
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SessionStarted(string Id, string Agent, string Model, bool Resumed) : RunEvent;

public sealed record ReasoningDelta(string Text) : RunEvent;

public sealed record TextDelta(string Text) : RunEvent;

public sealed record ToolStarted(string CallId, string Tool, JsonElement Input) : RunEvent;

public sealed record ToolFinished(string CallId, string Tool, string Status, string Output, bool Truncated, long Ms) : RunEvent
{
    public IReadOnlyList<Tools.ToolImage> Images { get; init; } = [];
}

/// <summary>A message sent during the run joined the conversation (it stops being "queued" on screen).</summary>
public sealed record QueuedMessageSent(string Text) : RunEvent;

public sealed record UsageReported(UsageRecord Usage) : RunEvent;

public sealed record CompactionHappened(string Trigger, string Summary) : RunEvent;

public sealed record LimitHit(string Limit) : RunEvent;

/// <summary>A provider or infrastructure problem. Retryable ones are followed by another attempt.</summary>
public sealed record RunError(string Message, bool Retryable) : RunEvent;

/// <summary>Something the user should see that isn't part of the conversation (agent switched, hook failed).</summary>
public sealed record Notice(string Message) : RunEvent;

/// <summary>How far a sub-agent run has got: its steps and tool calls so far. <paramref name="SubagentId"/> is the parent's tool call id, plus <c>#task</c> when the call ran several tasks.</summary>
public sealed record SubAgentProgress(string SubagentId, int Steps, int ToolCalls, bool Done) : RunEvent;

public sealed record RunDone(string Finish, int Exit, RunTotals Totals) : RunEvent;

public sealed record RunTotals(int Steps, int ToolCalls, long PromptTokens, long CachedTokens, long OutputTokens, long? ReasoningTokens, long Ms);

/// <summary>Receives a session's events. Implementations must not block.</summary>
public interface IRunEventSink
{
    void Emit(RunEvent e);
}
