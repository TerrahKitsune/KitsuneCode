namespace KitsuneCode.Core.Config;

/// <summary><c>"search": { "provider": "tavily", "apiKey": "{env:TAVILY_API_KEY}" }</c></summary>
public sealed class SearchConfig
{
    public string Provider { get; set; } = string.Empty;
    public SecretRef? ApiKey { get; set; }
}
