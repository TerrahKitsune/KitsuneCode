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
