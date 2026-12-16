using ModelContextProtocol.Authentication;

namespace KitsuneCode.Core.Mcp;

/// <summary>The SDK's token cache for one server, on its <c>oauth\</c> file: read on every use, so another session's refresh is picked up.</summary>
internal sealed class McpOAuthTokenCache(McpOAuthStore store, string server, string url, int port) : ITokenCache
{
    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) => ValueTask.FromResult(store.Read(server, url)?.Tokens);

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        store.Write(server, new McpOAuthFile(url, port, tokens));
        return ValueTask.CompletedTask;
    }
}
