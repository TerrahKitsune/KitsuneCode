using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Storage;

/// <summary>One model call's usage.</summary>
public sealed class UsageRecord
{
    public required string SessionId { get; init; }
    public string? MessageId { get; init; }
    public required ModelRef Model { get; init; }
    public required string AgentHash { get; init; }
    public long PromptTokens { get; init; }
    public long CachedTokens { get; init; }
    public long OutputTokens { get; init; }

    /// <summary>Null when the provider doesn't count reasoning separately (llama.cpp).</summary>
    public long? ReasoningTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
    public required string Finish { get; init; }
    public long DurationMs { get; init; }
    public long? TimeToFirstTokenMs { get; init; }

    /// <summary>llama.cpp's <c>timings</c> object as received.</summary>
    public string? Timings { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Empty for the conversation's own calls; <c>title</c> for the title call; <c>subagent</c> for every call a sub-agent made.</summary>
    public string Purpose { get; init; } = string.Empty;
}
