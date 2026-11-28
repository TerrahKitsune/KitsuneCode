using System.Text.Json;

namespace KitsuneCode.Core.Tools;

/// <summary>A tool the model can call.</summary>
public interface ITool
{
    string Name { get; }
    string Description { get; }
    /// <summary>The JSON schema of the arguments.</summary>
    JsonElement Parameters { get; }
    Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken);
}

/// <summary>A tool that stays offered but may not run now (an MCP tool the user disabled, or whose server they disconnected).</summary>
public interface IMaybeUnavailableTool : ITool
{
    /// <summary>Why a call is refused now, as the model is told; null when it can run. Checked before the tool's permission, so nobody is asked about a call that is refused anyway.</summary>
    string? Unavailable { get; }
}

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

/// <summary>What a tool call knows about its session.</summary>
public sealed class ToolContext
{
    /// <summary>The session the call belongs to, for a tool that needs to know it. The built-in tools don't.</summary>
    public string SessionId { get; init; } = "";
    public required string WorkingFolder { get; init; }
    /// <summary>The session's log folder, for full outputs; every agent may read it.</summary>
    public required string SessionLogDir { get; init; }
    public required string CallId { get; init; }
    /// <summary>The session's scratchpad, free to read and write like the working folder; null when the context has none.</summary>
    public string? ScratchDir { get; init; }
}
