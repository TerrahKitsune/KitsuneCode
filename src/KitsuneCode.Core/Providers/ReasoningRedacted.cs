namespace KitsuneCode.Core.Providers;

/// <summary>A redacted thinking block (Anthropic), kept to send back as is.</summary>
public sealed record ReasoningRedacted(string Data) : ProviderEvent;
