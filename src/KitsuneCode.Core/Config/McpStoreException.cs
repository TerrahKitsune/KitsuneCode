namespace KitsuneCode.Core.Config;

/// <summary>A change to <c>mcp.json</c> that can't be made; the message goes to the user as it is.</summary>
public sealed class McpStoreException(string message) : Exception(message);
