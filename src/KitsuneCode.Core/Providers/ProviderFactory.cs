using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>Creates the provider adapter for a configured model.</summary>
public interface IProviderFactory
{
    IChatProvider For(string providerName);
}

public sealed class ProviderFactory(Func<AppConfig> config, HttpClient http) : IProviderFactory
{
    private readonly Dictionary<string, IChatProvider> _providers = [];

    private AppConfig? _built;

    public ProviderFactory(AppConfig config, HttpClient http)
        : this(() => config, http)
    {
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public IChatProvider For(string providerName)
    {
        lock (_providers)
        {
            var app = config();

            // A new config (after /providers changed something) gets new adapters: their connection may have changed.
            if (!ReferenceEquals(app, _built))
            {
                _providers.Clear();
                _built = app;
            }
            if (_providers.TryGetValue(providerName, out var provider))
            {
                return provider;
            }

            var providerConfig = app.Providers[providerName];
            provider = providerConfig.Type switch
            {
                ProviderType.Anthropic => new AnthropicProvider(providerName, providerConfig, http),
                _ => new OpenAIProvider(providerName, providerConfig, http),
            };
            _providers[providerName] = provider;
            return provider;
        }
    }
}
