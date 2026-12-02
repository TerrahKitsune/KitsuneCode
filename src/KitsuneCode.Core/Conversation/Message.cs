namespace KitsuneCode.Core.Conversation;

public enum Role
{
    User,
    Assistant
}

/// <summary>Where a message stands: still streaming, finished, cut off by a dropped stream, or left by a dead run.</summary>
public enum MessageState
{
    Streaming,
    Complete,
    Incomplete,
    Interrupted
}

public enum ToolStatus
{
    Running,
    Ok,
    Error,
    Denied
}

/// <summary>
/// One message of a session, in order. Assistant messages hold the reasoning, text and tool calls (with their
/// results) of one model call. Every message records the agent snapshot and model it was sent with or answered by.
/// </summary>
public sealed class Message
{
    public string Id { get; init; } = Ids.New();
    public required string SessionId { get; init; }
    public int Seq { get; set; }
    public required Role Role { get; init; }
    public required string AgentHash { get; set; }
    public required ModelRef Model { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public MessageState State { get; set; } = MessageState.Complete;

    /// <summary>Written by KitsuneCode rather than typed by the user, e.g. a Stop hook's "continue".</summary>
    public bool Synthetic { get; init; }

    /// <summary>What made a synthetic message (e.g. "output limit", "compaction"), shown by <c>kc read</c>; null when unknown.</summary>
    public string? Source { get; init; }

    /// <summary>
    /// The sub-agent run the message belongs to: the parent's tool call id and the task's index (<c>call_abc#2</c>). Null for the
    /// session's own messages; a sub-agent's never enter the session's context, <c>kc read</c> or counts.
    /// </summary>
    public string? SubagentId { get; init; }

    /// <summary>The normalised finish reason of the model call that produced an assistant message.</summary>
    public string? Finish { get; set; }
    public string? Error { get; set; }
    public List<Part> Parts { get; init; } = [];

    public IEnumerable<ToolCallPart> ToolCalls => Parts.OfType<ToolCallPart>();
    public string Text => string.Concat(Parts.OfType<TextPart>().Select(p => p.Text));
}
