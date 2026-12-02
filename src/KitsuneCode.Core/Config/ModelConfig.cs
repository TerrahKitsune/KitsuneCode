using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

public sealed class ModelConfig
{
    /// <summary>The key of a <c>single</c> provider's model while its server does not answer.</summary>
    public const string OfflineKey = "(offline)";

    /// <summary>The output limit of a model whose entry gives none.</summary>
    public const int DefaultMaxOutputTokens = 32768;

    /// <summary>The provider's name, the name of the file the model is in; not written in the provider files.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>The key the model has in its provider's file; not written there. For a <c>single</c> provider's model, the loaded model's name or <see cref="OfflineKey"/>.</summary>
    [JsonIgnore]
    public string Key { get; set; } = string.Empty;

    /// <summary>The model's name, <c>provider/key</c>.</summary>
    [JsonIgnore]
    public string FullName => AppConfig.ModelName(Provider, Key);

    /// <summary>A <c>single</c> provider's model whose server does not answer.</summary>
    [JsonIgnore]
    public bool IsOffline => Key == OfflineKey;

    /// <summary>No output limit is sent: a <c>single</c> provider's server reported none.</summary>
    [JsonIgnore]
    public bool NoOutputLimit { get; set; }
    public string Id { get; set; } = string.Empty;

    /// <summary>The model's own name for the environment block, first in the name order; llama.cpp then asks the server, Anthropic uses the id.</summary>
    public string? Name { get; set; }

    /// <summary>Tokens of context. Unset means ask the server (llama.cpp reports it per slot); without an answer it is unknown, never guessed.</summary>
    public int? ContextWindow { get; set; }
    public int MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;
    public PreserveReasoning PreserveReasoning { get; set; } = PreserveReasoning.CurrentTurn;
    public bool ThinkTags { get; set; }

    /// <summary>Whether the model takes images. Unset means detect: the llama.cpp server says, Anthropic models do, otherwise no.</summary>
    public bool? Vision { get; set; }
    public ReasoningLevels? ReasoningLevels { get; set; }
    public string? ReasoningEffort { get; set; }
    public double? CompactAt { get; set; }

    /// <summary>A disabled model keeps its entry but can't be picked: not by <c>/model</c>, <c>--model</c>, <c>session_start</c> or <c>subagent</c>.</summary>
    public bool Disabled { get; set; }

    /// <summary>A <c>single</c> provider's model while its server does not answer.</summary>
    public static ModelConfig Offline(string provider) => new() { Provider = provider, Key = OfflineKey, Id = OfflineKey, NoOutputLimit = true };
}
