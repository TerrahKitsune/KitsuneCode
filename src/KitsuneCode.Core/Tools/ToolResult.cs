namespace KitsuneCode.Core.Tools;

/// <summary>What a tool returns: the text the model sees, and whether it is an error.</summary>
public sealed record ToolResult(string Output, bool IsError = false, bool Denied = false)
{
    /// <summary>Set when the output was cut to the agent's limits; the whole output is in <see cref="FullOutputPath"/>.</summary>
    public bool Truncated { get; init; }
    public string? FullOutputPath { get; init; }

    /// <summary>Images the tool returned, saved in the session's log folder.</summary>
    public IReadOnlyList<ToolImage> Images { get; init; } = [];

    public static ToolResult Error(string message) => new(message, true);

    public static ToolResult Deny(string message) => new(message, true, true);
}
