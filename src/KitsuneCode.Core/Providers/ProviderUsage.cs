namespace KitsuneCode.Core.Providers;

public sealed record ProviderUsage(long Prompt, long Cached, long Output, long? Reasoning, long? CacheWrite, string? Timings);
