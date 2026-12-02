using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Providers;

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
