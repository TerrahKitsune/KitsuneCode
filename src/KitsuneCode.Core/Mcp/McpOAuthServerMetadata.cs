using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Mcp;

/// <summary>The part of an authorization server's RFC 8414 metadata that signing out needs.</summary>
internal sealed record McpOAuthServerMetadata([property: JsonPropertyName("revocation_endpoint")] Uri? RevocationEndpoint);
