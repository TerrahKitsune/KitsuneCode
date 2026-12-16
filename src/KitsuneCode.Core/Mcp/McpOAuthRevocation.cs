using System.Net.Http.Json;
using KitsuneCode.Core.Logging;
using ModelContextProtocol.Authentication;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// Revokes a signed-out server's tokens (RFC 7009) at the <c>revocation_endpoint</c> its authorization server names in its metadata
/// (RFC 8414, or OpenID Connect discovery); an authorization server without one has nothing to call. Best effort: a failure is
/// logged, without the tokens.
/// </summary>
internal static class McpOAuthRevocation
{
    public static async Task RevokeAsync(string server, TokenContainer tokens, HttpClient http, FileLog log, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(tokens.AuthorizationServer, UriKind.Absolute, out var issuer))
        {
            return;
        }

        try
        {
            var metadata = await MetadataAsync(issuer, http, cancellationToken);
            if (metadata?.RevocationEndpoint is not { } endpoint)
            {
                log.Write($"mcp {server}: signed out; the authorization server offers no revocation");
                return;
            }

            if (tokens.RefreshToken is { Length: > 0 } refresh)
            {
                await RevokeOneAsync(server, endpoint, refresh, "refresh_token", tokens, http, log, cancellationToken);
            }

            await RevokeOneAsync(server, endpoint, tokens.AccessToken, "access_token", tokens, http, log, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or NotSupportedException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            log.Write($"mcp {server}: signed out; the tokens could not be revoked", e);
        }
    }

    /// <summary>The authorization server's metadata from the first of its well-known addresses that has it, as the SDK looks.</summary>
    private static async Task<McpOAuthServerMetadata?> MetadataAsync(Uri issuer, HttpClient http, CancellationToken cancellationToken)
    {
        foreach (var address in MetadataUris(issuer))
        {
            using var response = await http.GetAsync(address, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<McpOAuthServerMetadata>(cancellationToken);
            }
        }

        return null;
    }

    /// <summary>
    /// RFC 8414 puts the well-known path between the host and the issuer's own path; OpenID Connect providers also answer at
    /// <c>openid-configuration</c>, inserted the same way or after the issuer's path.
    /// </summary>
    private static IEnumerable<Uri> MetadataUris(Uri issuer)
    {
        string host = issuer.GetLeftPart(UriPartial.Authority);
        string path = issuer.AbsolutePath.TrimEnd('/');
        string[] addresses =
        [
            $"{host}/.well-known/oauth-authorization-server{path}",
            $"{host}/.well-known/openid-configuration{path}",
            $"{host}{path}/.well-known/openid-configuration",
        ];
        return addresses.Distinct().Select(address => new Uri(address));
    }

    private static async Task RevokeOneAsync(string server, Uri endpoint, string token, string hint, TokenContainer tokens, HttpClient http, FileLog log, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = hint };
        if (tokens.ClientId is { } clientId)
        {
            form["client_id"] = clientId;
        }

        if (tokens.ClientSecret is { } secret)
        {
            form["client_secret"] = secret;
        }

        using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form), cancellationToken);
        log.Write($"mcp {server}: revoking the {hint.Replace('_', ' ')} answered {(int)response.StatusCode}");
    }
}
