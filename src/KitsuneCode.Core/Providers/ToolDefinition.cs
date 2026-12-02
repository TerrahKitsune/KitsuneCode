using System.Text.Json;

namespace KitsuneCode.Core.Providers;

public sealed record ToolDefinition(string Name, string Description, JsonElement Parameters);
