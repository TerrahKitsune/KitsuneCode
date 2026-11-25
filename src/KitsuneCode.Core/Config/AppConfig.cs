using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary><c>config.json</c>: the defaults, shell, retries and the other general settings. Providers and models are in <c>providers</c>.</summary>
public sealed class AppConfig
{
    /// <summary>The providers, read from <c>providers\*.json</c> (the file's name is the provider's name); never from this file.</summary>
    [JsonIgnore] public Dictionary<string, ProviderConfig> Providers { get; set; } = [];
    /// <summary>Every model of every provider file by its name, <c>provider/key</c> (the key is unique within its file), disabled ones included.</summary>
    [JsonIgnore] public Dictionary<string, ModelConfig> Models { get; set; } = [];
    /// <summary>The file each provider was read from, by provider name.</summary>
    [JsonIgnore] public Dictionary<string, string> ProviderFiles { get; set; } = [];

    /// <summary>A model's name: the provider's name, <c>/</c>, and the key it has in that provider's file (which may itself contain <c>/</c>).</summary>
    public static string ModelName(string provider, string key) => $"{provider}/{key}";

    /// <summary>The names to use for a name that is only a key some provider has, as a sentence to add to an error; empty when no provider has it.</summary>
    public string FullNameHint(string name)
    {
        var full = Models.Where(m => m.Value.Key == name).Select(m => m.Key).Order(StringComparer.Ordinal).ToList();
        return full.Count == 0 ? "" : $" A model is named provider/key; use {string.Join(" or ", full)}.";
    }

    /// <summary>Whether the name starts with the name of a provider, as a full name does.</summary>
    public bool NamesProvider(string name) => name.IndexOf('/') is > 0 and var slash && Providers.ContainsKey(name[..slash]);

    /// <summary>Whether the model exists and is not disabled.</summary>
    public bool IsAvailable(string model) => Models.TryGetValue(model, out var m) && !m.Disabled;

    /// <summary>The names of the models that can be used.</summary>
    public IEnumerable<string> AvailableModels => Models.Where(m => !m.Value.Disabled).Select(m => m.Key).Order(StringComparer.Ordinal);

    /// <summary>The default model: the configured one, else the first available; null when there is none.</summary>
    public string? DefaultModelName => Defaults.Model ?? AvailableModels.FirstOrDefault();
    public DefaultsConfig Defaults { get; set; } = new();
    public ShellConfig? Shell { get; set; }
    public int Retries { get; set; } = 3;
    /// <summary>How a session gets its title: the first prompt, or one extra model call after the first answer.</summary>
    public TitleMode Titles { get; set; } = TitleMode.FirstPrompt;
    /// <summary>The model for the title call; the session's own model when not set.</summary>
    public string? TitleModel { get; set; }
    /// <summary>The web search provider; without one the <c>websearch</c> tool isn't offered.</summary>
    public SearchConfig? Search { get; set; }
}

/// <summary><c>"search": { "provider": "tavily", "apiKey": "{env:TAVILY_API_KEY}" }</c></summary>
public sealed class SearchConfig
{
    public string Provider { get; set; } = "";
    public SecretRef? ApiKey { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<TitleMode>))]
public enum TitleMode { [JsonStringEnumMemberName("first-prompt")] FirstPrompt, [JsonStringEnumMemberName("generated")] Generated }

public sealed class ProviderConfig
{
    public ProviderType Type { get; set; }
    public string? BaseUrl { get; set; }
    public SecretRef? ApiKey { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderType>))]
public enum ProviderType { [JsonStringEnumMemberName("openai")] OpenAI, [JsonStringEnumMemberName("anthropic")] Anthropic }

public sealed class ModelConfig
{
    /// <summary>The provider's name, the name of the file the model is in; not written in the provider files.</summary>
    public string Provider { get; set; } = "";
    /// <summary>The key the model has in its provider's file; not written there.</summary>
    [JsonIgnore] public string Key { get; set; } = "";
    public string Id { get; set; } = "";
    /// <summary>The model's own name for the environment block, first in the name order; llama.cpp then asks the server, Anthropic uses the id.</summary>
    public string? Name { get; set; }
    /// <summary>Tokens of context. Unset means ask the server (llama.cpp reports it per slot); without an answer it is unknown, never guessed.</summary>
    public int? ContextWindow { get; set; }
    public int MaxOutputTokens { get; set; } = 32768;
    public PreserveReasoning PreserveReasoning { get; set; } = PreserveReasoning.CurrentTurn;
    public bool ThinkTags { get; set; }
    /// <summary>Whether the model takes images. Unset means detect: the llama.cpp server says, Anthropic models do, otherwise no.</summary>
    public bool? Vision { get; set; }
    public ReasoningLevels? ReasoningLevels { get; set; }
    public string? ReasoningEffort { get; set; }
    public double? CompactAt { get; set; }
    /// <summary>A disabled model keeps its entry but can't be picked: not by <c>/model</c>, <c>--model</c>, <c>session_start</c> or <c>subagent</c>.</summary>
    public bool Disabled { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PreserveReasoning>))]
public enum PreserveReasoning { [JsonStringEnumMemberName("none")] None, [JsonStringEnumMemberName("currentTurn")] CurrentTurn, [JsonStringEnumMemberName("all")] All }

/// <summary>
/// The reasoning levels a model allows: a list of names for OpenAI-compatible models
/// (sent as <c>reasoning_effort</c>), or level → thinking budget for Anthropic.
/// </summary>
[JsonConverter(typeof(ReasoningLevelsJsonConverter))]
public sealed class ReasoningLevels
{
    public IReadOnlyList<string> Names { get; }
    public IReadOnlyDictionary<string, int>? Budgets { get; }

    public ReasoningLevels(IReadOnlyList<string> names) => Names = names;

    public ReasoningLevels(IReadOnlyDictionary<string, int> budgets)
    {
        Budgets = budgets;
        Names = [.. budgets.Keys];
    }
}

sealed class ReasoningLevelsJsonConverter : JsonConverter<ReasoningLevels>
{
    public override ReasoningLevels Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.StartArray => new ReasoningLevels(JsonSerializer.Deserialize<List<string>>(ref reader, options)!),
            JsonTokenType.StartObject => new ReasoningLevels(JsonSerializer.Deserialize<Dictionary<string, int>>(ref reader, options)!),
            _ => throw new JsonException("must be a list of level names or an object of level → thinking budget"),
        };

    public override void Write(Utf8JsonWriter writer, ReasoningLevels value, JsonSerializerOptions options)
    {
        if (value.Budgets is not null) JsonSerializer.Serialize(writer, value.Budgets, options);
        else JsonSerializer.Serialize(writer, value.Names, options);
    }
}

public sealed class DefaultsConfig
{
    public string Agent { get; set; } = "build";
    public string? Model { get; set; }
    public double CompactAt { get; set; } = 0.85;
}

public sealed class ShellConfig
{
    public ShellKind Kind { get; set; } = ShellKind.Bash;
    public string? Path { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ShellKind>))]
public enum ShellKind { [JsonStringEnumMemberName("bash")] Bash, [JsonStringEnumMemberName("powershell")] PowerShell }
