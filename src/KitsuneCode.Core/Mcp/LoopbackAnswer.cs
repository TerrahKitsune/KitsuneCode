namespace KitsuneCode.Core.Mcp;

/// <summary>What the authorization server sent back in the redirect: a code to exchange, or an error (the person refused or cancelled).</summary>
internal sealed record LoopbackAnswer(string? Code, string? State, string? Iss, string? Error);
