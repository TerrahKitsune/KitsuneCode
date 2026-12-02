namespace KitsuneCode.Core.Providers;

public sealed record ToolCallBegun(int Index, string CallId, string Name) : ProviderEvent;
