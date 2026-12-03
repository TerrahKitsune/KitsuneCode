using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Core.Control;

/// <summary>An MCP server's status on the control pipe: <c>name</c>, <c>transport</c> (<c>stdio</c> or <c>http</c>), <c>state</c>, <c>toolCount</c>, <c>error</c> and <c>toolsFromCache</c>.</summary>
public static class McpServerJson
{
    public static JsonObject ToJson(McpServerStatus status) => new()
    {
        ["name"] = status.Name,
        ["transport"] = status.Transport == McpTransport.Http ? "http" : "stdio",
        ["state"] = State(status.State),
        ["toolCount"] = status.ToolCount,
        ["error"] = status.Error,
        ["toolsFromCache"] = status.ToolsFromCache,
    };

    public static McpServerStatus FromJson(JsonObject json) => new(
        json["name"]!.GetValue<string>(),
        json["transport"]!.GetValue<string>() == "http" ? McpTransport.Http : McpTransport.Stdio,
        Enum.GetValues<McpServerState>().First(s => State(s) == json["state"]!.GetValue<string>()),
        json["toolCount"]!.GetValue<int>(),
        json["error"]?.GetValue<string>(),
        json["toolsFromCache"]?.GetValue<bool>() ?? false);

    /// <summary>The state as written on the wire: the name of the member in lower camel case.</summary>
    public static string State(McpServerState state)
    {
        string name = state.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
