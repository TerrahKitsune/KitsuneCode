using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Mcp;

/// <summary>How one MCP server is doing, for <c>/mcp</c> and the status bar.</summary>
/// <param name="Name">The server's name in <c>mcp.json</c>.</param>
/// <param name="Transport">How kc talks to it.</param>
/// <param name="State">Where its connection is.</param>
/// <param name="ToolCount">How many tools it offers.</param>
/// <param name="Error">Why it failed or stopped; null when it didn't.</param>
/// <param name="ToolsFromCache">The tools are the ones the server reported last time (<c>cache\mcp\</c>); it has not reported them this session.</param>
/// <param name="SignedIn">An http server with a saved sign-in (<c>oauth\</c>) for its current URL.</param>
public sealed record McpServerStatus(string Name, McpTransport Transport, McpServerState State, int ToolCount, string? Error, bool ToolsFromCache = false, bool SignedIn = false);
