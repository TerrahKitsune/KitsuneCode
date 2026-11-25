using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Providers;

/// <summary>One model API. Streams a single model call as <see cref="ProviderEvent"/>s.</summary>
public interface IChatProvider
{
    /// <summary>
    /// Streams one call. Throws <see cref="ProviderException"/> for API and connection problems; whatever was
    /// streamed before the exception is the partial reply.
    /// </summary>
    IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, CancellationToken cancellationToken);
}

/// <summary>A provider whose server can say which model it has loaded (llama.cpp).</summary>
public interface ILoadedModelLookup
{
    /// <summary>What the server says about the loaded model; <paramref name="askSlots"/> also asks <c>/slots</c> for the context when <c>/props</c> has none. Throws when the server can't be asked.</summary>
    Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false);

    /// <summary>The id of the first model the server lists on <c>/models</c>; null when it lists none or answers with an error. Throws when the server can't be reached.</summary>
    Task<string?> FirstListedModelAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The loaded model's name (the GGUF file name), whether it takes images, the context per slot, the slot count, its reasoning levels, the output
/// limit and the reasoning format (llama.cpp's <c>reasoning_format</c>); null for what the server doesn't say.
/// </summary>
public sealed record LoadedModelInfo(string? Name, bool? Vision, int? ContextWindow = null, int? Slots = null, IReadOnlyList<string>? ReasoningLevels = null,
    int? MaxOutputTokens = null, string? ReasoningFormat = null);

/// <summary>
/// One model call. <see cref="Messages"/> is the context as the agent loop decided it (compaction applied); each
/// provider decides which reasoning to send back, from <see cref="Model"/> and its own rules.
/// </summary>
public sealed record ChatRequest(
    ModelRef Model,
    ModelConfig Config,
    string SystemPrompt,
    IReadOnlyList<Message> Messages,
    IReadOnlyList<ToolDefinition> Tools,
    string? ReasoningEffort,
    bool? VisionOverride = null,
    bool NoToolCalls = false)
{
    // NoToolCalls keeps the tool definitions in the request (so the prompt prefix and its cache stay) but forbids calling them.
    /// <summary>Whether images are sent: the session's resolved answer, else the model's configured flag, else no.</summary>
    public bool Vision => VisionOverride ?? Config.Vision ?? false;
}

public sealed record ToolDefinition(string Name, string Description, JsonElement Parameters);

public abstract record ProviderEvent;

public sealed record ReasoningChunk(string Text) : ProviderEvent;

/// <summary>Closes the current reasoning block with its signature (Anthropic).</summary>
public sealed record ReasoningSigned(string Signature) : ProviderEvent;

/// <summary>A redacted thinking block (Anthropic), kept to send back as is.</summary>
public sealed record ReasoningRedacted(string Data) : ProviderEvent;

public sealed record TextChunk(string Text) : ProviderEvent;

public sealed record ToolCallBegun(int Index, string CallId, string Name) : ProviderEvent;

public sealed record ToolCallArguments(int Index, string Fragment) : ProviderEvent;

/// <summary>The end of a call: the normalised finish reason (stop, tool_calls, length) and the usage.</summary>
public sealed record CallFinished(string Finish, ProviderUsage Usage) : ProviderEvent;

public sealed record ProviderUsage(long Prompt, long Cached, long Output, long? Reasoning, long? CacheWrite, string? Timings);

public enum ProviderErrorKind { Connection, Server, RateLimited, StreamDropped, Auth, BadRequest, ContextOverflow, Config }

public sealed class ProviderException(ProviderErrorKind kind, string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public ProviderErrorKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public bool Retryable => Kind is ProviderErrorKind.Connection or ProviderErrorKind.Server
        or ProviderErrorKind.RateLimited or ProviderErrorKind.StreamDropped;
}
