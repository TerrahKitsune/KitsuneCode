using System.Text.Json;

namespace KitsuneCode.Core.Conversation;

public enum Role { User, Assistant }

/// <summary>Where a message stands: still streaming, finished, cut off by a dropped stream, or left by a dead run.</summary>
public enum MessageState { Streaming, Complete, Incomplete, Interrupted }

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

/// <summary>The provider configuration name and the model id sent to it, plus the config's model name.</summary>
public sealed record ModelRef(string Name, string Provider, string Id)
{
    public bool SameModel(ModelRef other) => Provider == other.Provider && Id == other.Id;
    public override string ToString() => Name;
}

public abstract class Part
{
    public string Id { get; init; } = Ids.New();
}

public sealed class TextPart : Part
{
    public string Text { get; set; } = "";
}

public sealed class ReasoningPart : Part
{
    public string Text { get; set; } = "";
    /// <summary>Anthropic's signature, which must go back unchanged.</summary>
    public string? Signature { get; set; }
    /// <summary>Anthropic's redacted thinking, sent back as is.</summary>
    public string? Redacted { get; set; }
}

/// <summary>An image the user attached to a message (pasted or <c>@path</c>), saved in the session's log folder.</summary>
public sealed class ImagePart : Part
{
    public required Tools.ToolImage Image { get; init; }
}

public enum ToolStatus { Running, Ok, Error, Denied }

public sealed class ToolCallPart : Part
{
    public required string CallId { get; init; }
    public required string Tool { get; init; }
    public JsonElement Input { get; set; }
    /// <summary>The raw arguments text when it wasn't valid JSON.</summary>
    public string? RawInput { get; set; }
    public string Output { get; set; } = "";
    public ToolStatus Status { get; set; } = ToolStatus.Running;
    public DateTimeOffset? StartedAt { get; set; }
    public long? Ms { get; set; }
    public bool HookChanged { get; set; }
    public bool Truncated { get; set; }
    /// <summary>Set by pruning in older versions: what is sent for this call is a stub pointing at <see cref="FullOutputPath"/>; <see cref="Output"/> keeps the whole text.</summary>
    public bool Pruned { get; set; }
    /// <summary>The untruncated output, saved in the session's log folder.</summary>
    public string? FullOutputPath { get; set; }
    /// <summary>Images the tool returned, saved in the session's log folder.</summary>
    public List<Tools.ToolImage> Images { get; set; } = [];
}

/// <summary>
/// A compaction marker. From here on, the model sees the system prompt, <see cref="Summary"/> and the messages from
/// <see cref="KeepFromSeq"/> on. Nothing before it is deleted.
/// </summary>
public sealed class CompactionPart : Part
{
    public string Summary { get; set; } = "";
    public string Trigger { get; set; } = "manual";
    public int KeepFromSeq { get; set; }
    /// <summary>Set when the compaction cut inside a turn: the turn's own prompt (this message) is kept verbatim after the summary.</summary>
    public int? PromptSeq { get; set; }
}

public static class Ids
{
    public static string New() => Guid.CreateVersion7().ToString("N");
    public static string NewSession() => "ses_" + Guid.CreateVersion7().ToString("N");
}
