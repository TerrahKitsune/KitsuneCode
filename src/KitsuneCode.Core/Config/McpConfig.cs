using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter<McpTransport>))]
public enum McpTransport
{
    [JsonStringEnumMemberName("stdio")]
    Stdio,
    [JsonStringEnumMemberName("http")]
    Http,
}

/// <summary><c>mcp.json</c>: the MCP servers agents can use.</summary>
public sealed class McpConfig
{
    public Dictionary<string, McpServerConfig> Servers { get; set; } = [];
}
