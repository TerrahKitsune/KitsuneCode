using ModelContextProtocol.Authentication;

namespace KitsuneCode.Core.Mcp;

/// <summary>A server's sign-in as kept in <c>oauth\</c>.</summary>
/// <param name="Url">The server's <c>url</c> as configured (before <c>{env:…}</c> is filled in), which the tokens were given for.</param>
/// <param name="RedirectPort">The loopback port the client was registered with: <c>http://127.0.0.1:&lt;port&gt;/callback</c>.</param>
/// <param name="Tokens">What the SDK keeps: the tokens and the dynamically registered client; null until a sign-in.</param>
internal sealed record McpOAuthFile(string Url, int RedirectPort, TokenContainer? Tokens);
