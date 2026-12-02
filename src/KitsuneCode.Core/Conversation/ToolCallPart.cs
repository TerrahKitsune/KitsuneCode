using System.Text.Json;

namespace KitsuneCode.Core.Conversation;

public sealed class ToolCallPart : Part
{
    public required string CallId { get; init; }
    public required string Tool { get; init; }
    public JsonElement Input { get; set; }

    /// <summary>The raw arguments text when it wasn't valid JSON.</summary>
    public string? RawInput { get; set; }
    public string Output { get; set; } = string.Empty;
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
