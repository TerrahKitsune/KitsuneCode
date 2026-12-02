using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter<TitleMode>))]
public enum TitleMode
{
    [JsonStringEnumMemberName("first-prompt")]
    FirstPrompt,
    [JsonStringEnumMemberName("generated")]
    Generated
}

[JsonConverter(typeof(JsonStringEnumConverter<CacheLifetime>))]
public enum CacheLifetime
{
    [JsonStringEnumMemberName("5m")]
    FiveMinutes,
    [JsonStringEnumMemberName("1h")]
    OneHour
}

[JsonConverter(typeof(JsonStringEnumConverter<ProviderType>))]
public enum ProviderType
{
    [JsonStringEnumMemberName("openai")]
    OpenAI,
    [JsonStringEnumMemberName("anthropic")]
    Anthropic,

    /// <summary>One OpenAI-compatible server and the one model it has loaded, found out by asking it; its file has no models.</summary>
    [JsonStringEnumMemberName("single")]
    Single,

    /// <summary>DeepSeek: a fixed address, the OpenAI format, and an account whose balance kc can read.</summary>
    [JsonStringEnumMemberName("deepseek")]
    DeepSeek,
}

[JsonConverter(typeof(JsonStringEnumConverter<PreserveReasoning>))]
public enum PreserveReasoning
{
    [JsonStringEnumMemberName("none")]
    None,
    [JsonStringEnumMemberName("currentTurn")]
    CurrentTurn,
    [JsonStringEnumMemberName("all")]
    All
}

[JsonConverter(typeof(JsonStringEnumConverter<ShellKind>))]
public enum ShellKind
{
    [JsonStringEnumMemberName("bash")]
    Bash,
    [JsonStringEnumMemberName("powershell")]
    PowerShell
}

/// <summary><c>config.json</c>: the defaults, shell, retries and the other general settings. Providers and models are in <c>providers</c>.</summary>
public sealed class AppConfig
{
    /// <summary>The providers, read from <c>providers\*.json</c> (the file's name is the provider's name); never from this file.</summary>
    [JsonIgnore]
    public Dictionary<string, ProviderConfig> Providers { get; set; } = [];

    /// <summary>Every model of every provider file by its name, <c>provider/key</c> (the key is unique within its file), disabled ones included.</summary>
    [JsonIgnore]
    public Dictionary<string, ModelConfig> Models { get; set; } = [];

    /// <summary>The file each provider was read from, by provider name.</summary>
    [JsonIgnore]
    public Dictionary<string, string> ProviderFiles { get; set; } = [];

    /// <summary>
    /// The one model of each <c>single</c> provider as its server last described it, by provider name. A provider whose server has not
    /// answered in this process is offline.
    /// </summary>
    [JsonIgnore]
    public ConcurrentDictionary<string, ModelConfig> ServerModels { get; } = new();

    /// <summary>The names of the models that can be used; a <c>single</c> provider's is the name of its loaded model, or offline.</summary>
    public IEnumerable<string> AvailableModels =>
        Models.Where(m => !m.Value.Disabled).Select(m => m.Key)
            .Concat(Providers.Where(p => p.Value.Type == ProviderType.Single).Select(p => ServerModel(p.Key).FullName))
            .Order(StringComparer.Ordinal);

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

    /// <summary>A model's name: the provider's name, <c>/</c>, and the key it has in that provider's file (which may itself contain <c>/</c>).</summary>
    public static string ModelName(string provider, string key) => $"{provider}/{key}";

    /// <summary>The names to use for a name that is only a key some provider has, as a sentence to add to an error; empty when no provider has it.</summary>
    public string FullNameHint(string name)
    {
        var full = Models.Where(m => m.Value.Key == name).Select(m => m.Key).Order(StringComparer.Ordinal).ToList();
        return full.Count == 0 ? string.Empty : $" A model is named provider/key; use {string.Join(" or ", full)}.";
    }

    /// <summary>Whether the name starts with the name of a provider, as a full name does.</summary>
    public bool NamesProvider(string name) => name.IndexOf('/') is > 0 and var slash && Providers.ContainsKey(name[..slash]);

    /// <summary>The provider of a name under a <c>single</c> provider, which stands for whatever its server has loaded; null for any other name.</summary>
    public string? SingleProviderOf(string name) =>
        name.IndexOf('/') is > 0 and var slash && Providers.TryGetValue(name[..slash], out var provider) && provider.Type == ProviderType.Single ? name[..slash] : null;

    /// <summary>The model of a <c>single</c> provider: what its server last reported, else offline.</summary>
    public ModelConfig ServerModel(string provider) => ServerModels.TryGetValue(provider, out var model) ? model : ModelConfig.Offline(provider);

    /// <summary>The model a name stands for: the entry of that name, or the loaded model of the <c>single</c> provider it names; null when there is none.</summary>
    public ModelConfig? Find(string name) =>
        Models.TryGetValue(name, out var model) ? model : SingleProviderOf(name) is { } provider ? ServerModel(provider) : null;

    /// <summary>Whether two names stand for the same model: the same name, or two names under one <c>single</c> provider.</summary>
    public bool SameModel(string a, string b) => a == b || (SingleProviderOf(a) is { } provider && provider == SingleProviderOf(b));

    /// <summary>The name a model goes by now: a <c>single</c> provider's is that of what its server last reported loaded, or offline.</summary>
    public string CurrentName(string name) => SingleProviderOf(name) is { } provider ? ServerModel(provider).FullName : name;

    /// <summary>Whether the model exists and is not disabled.</summary>
    public bool IsAvailable(string model) => Find(model) is { Disabled: false };
}
