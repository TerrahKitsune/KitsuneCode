namespace KitsuneCode.Core.Tools;

/// <summary>What a tool call knows about its session.</summary>
public sealed class ToolContext
{
    /// <summary>The session the call belongs to, for a tool that needs to know it. The built-in tools don't.</summary>
    public string SessionId { get; init; } = string.Empty;
    public required string WorkingFolder { get; init; }

    /// <summary>The session's log folder, for full outputs; every agent may read it.</summary>
    public required string SessionLogDir { get; init; }
    public required string CallId { get; init; }

    /// <summary>The session's scratchpad, free to read and write like the working folder; null when the context has none.</summary>
    public string? ScratchDir { get; init; }
}
