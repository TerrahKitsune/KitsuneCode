namespace KitsuneCode.Core.Events;

/// <summary>How far a sub-agent run has got: its steps and tool calls so far. <paramref name="SubagentId"/> is the parent's tool call id, plus <c>#task</c> when the call ran several tasks.</summary>
public sealed record SubAgentProgress(string SubagentId, int Steps, int ToolCalls, bool Done) : SessionEvent
{
    public override EventType Type => EventType.Subagent;
}
