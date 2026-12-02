namespace KitsuneCode.Core.Providers;

/// <summary>The end of a call: the normalised finish reason (stop, tool_calls, length) and the usage.</summary>
public sealed record CallFinished(string Finish, ProviderUsage Usage) : ProviderEvent;
