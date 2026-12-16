namespace KitsuneCode.Core.Mcp;

/// <summary>A sign-in that did not happen; the flow's <see cref="McpSignInFlow.Outcome"/> says why.</summary>
internal sealed class McpSignInException(string message) : Exception(message);
