using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary><c>mcp.json</c>: the MCP servers agents can use.</summary>
public sealed class McpConfig
{
    public Dictionary<string, McpServerConfig> Servers { get; set; } = [];
}

public sealed class McpServerConfig
{
    public McpTransport Type { get; set; }
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    /// <summary>Extra environment for a stdio server. Values may be secret references, resolved at start.</summary>
    public Dictionary<string, string> Env { get; set; } = [];
    public string? Url { get; set; }
    /// <summary>Extra headers for an http server. A value may be a secret reference, or contain {env:NAME} or {env:NAME:default}.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];
    public int TimeoutMs { get; set; } = 300000;
    /// <summary>Tools the user disabled, by the name the server reports (not the <c>mcp__</c> name): still offered, but a call is refused.</summary>
    public List<string> DisabledTools { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter<McpTransport>))]
public enum McpTransport
{
    [JsonStringEnumMemberName("stdio")] Stdio,
    [JsonStringEnumMemberName("http")] Http,
}
