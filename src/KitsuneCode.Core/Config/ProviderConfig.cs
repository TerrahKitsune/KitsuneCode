using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

public sealed class ProviderConfig
{
    /// <summary>DeepSeek's address, which a <c>deepseek</c> provider always uses.</summary>
    public const string DeepSeekAddress = "https://api.deepseek.com";

    public ProviderType Type { get; set; }
    public string? BaseUrl { get; set; }
    public SecretRef? ApiKey { get; set; }

    /// <summary>
    /// How long an <c>anthropic</c> provider keeps the prompt cache: <c>"5m"</c> (the API's default, also when not set) or <c>"1h"</c>,
    /// which costs more to write and survives a pause. Only for a provider known to take it; another vendor's endpoint may refuse it.
    /// </summary>
    public CacheLifetime? CacheLifetime { get; set; }

    /// <summary>
    /// The address kc calls: the vendor's own for a vendor type, else the written <c>baseUrl</c>. An <c>anthropic</c> address that is only
    /// a host gets <c>/v1</c>, where that API lives; one with a path of its own is another server's and is left as written.
    /// </summary>
    [JsonIgnore]
    public string? Address => Type switch
    {
        ProviderType.DeepSeek => DeepSeekAddress,
        ProviderType.Anthropic when BaseUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath == "/" => url.TrimEnd('/') + "/v1",
        _ => BaseUrl,
    };

    /// <summary>Whether the server may say which model it has loaded (llama.cpp's <c>/props</c>); a vendor's API does not.</summary>
    [JsonIgnore]
    public bool ReportsLoadedModel => Type is ProviderType.OpenAI or ProviderType.Single;

    /// <summary>The type as the provider file writes it.</summary>
    public static string TypeName(ProviderType type) => type switch
    {
        ProviderType.Anthropic => "anthropic", ProviderType.Single => "single", ProviderType.DeepSeek => "deepseek", _ => "openai",
    };
}
