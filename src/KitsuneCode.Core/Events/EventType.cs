namespace KitsuneCode.Core.Events;

/// <summary>One member per kind of event; on the wire it is the lower snake case of the name (<c>ToolStart</c> is <c>tool_start</c>).</summary>
public enum EventType
{
    Session,
    User,
    Reasoning,
    Text,
    ToolStart,
    ToolEnd,
    QueuedSent,
    Usage,
    Compaction,
    Limit,
    Error,
    Subagent,
    Notice,
    ReviewStarted,
    Done,
    Command,
    State,
    Pending,
    Answered,
    Closed,
    Reset,
}
