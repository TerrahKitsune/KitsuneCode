using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>Creates the provider adapter for a configured model.</summary>
public interface IProviderFactory
{
    IChatProvider For(string providerName);
}

public sealed class ProviderFactory(AppConfig config, HttpClient http) : IProviderFactory
{
    readonly Dictionary<string, IChatProvider> _providers = [];

    public IChatProvider For(string providerName)
    {
        lock (_providers)
        {
            if (_providers.TryGetValue(providerName, out var provider)) return provider;
            var providerConfig = config.Providers[providerName];
            provider = providerConfig.Type switch
            {
                ProviderType.Anthropic => new AnthropicProvider(providerName, providerConfig, http),
                _ => new OpenAIProvider(providerName, providerConfig, http),
            };
            _providers[providerName] = provider;
            return provider;
        }
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
}
