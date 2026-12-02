using System.Text.Json;

namespace KitsuneCode.Core.Mcp;

/// <summary>A tool as its server reports it: its own name, not the <c>mcp__</c> one.</summary>
public sealed record McpReportedTool(string Name, string? Description, JsonElement InputSchema);
