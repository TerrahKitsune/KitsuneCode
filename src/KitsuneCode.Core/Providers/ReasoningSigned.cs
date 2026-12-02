namespace KitsuneCode.Core.Providers;

/// <summary>Closes the current reasoning block with its signature (Anthropic).</summary>
public sealed record ReasoningSigned(string Signature) : ProviderEvent;
