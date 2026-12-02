using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// The one model of a <c>single</c> provider: whatever its server has loaded. Its name is the first id the server lists on <c>/models</c>
/// (llama.cpp lists the alias when it was started with one, else the model file), without a folder path or a <c>.gguf</c> ending. What
/// llama.cpp's <c>/props</c> reports describes it; nothing about it is written. A server that does not answer, or lists no model, is offline.
/// </summary>
public static class SingleModel
{
    /// <summary>How long kc waits for the server's answer before taking it as offline.</summary>
    public static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(3);

    /// <summary>The loaded model's name from the id the server lists: without a folder path or a <c>.gguf</c> ending.</summary>
    public static string NameOf(string listedId)
    {
        string name = listedId[(listedId.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^5];
        }

        return name.Length > 0 ? name : listedId;
    }

    /// <summary>The model as the server describes it. The thinking is in <c>&lt;think&gt;</c> tags only when the server leaves it in the text (<c>none</c>).</summary>
    public static ModelConfig From(string provider, string listedId, LoadedModelInfo? info) => new()
    {
        Provider = provider,
        Key = NameOf(listedId),
        Id = listedId,
        Name = info?.Name,
        ContextWindow = info?.ContextWindow,
        Vision = info?.Vision,
        ReasoningLevels = info?.ReasoningLevels is { } levels ? new ReasoningLevels(levels) : null,
        MaxOutputTokens = info?.MaxOutputTokens ?? ModelConfig.DefaultMaxOutputTokens,
        NoOutputLimit = info?.MaxOutputTokens is null,
        ThinkTags = info?.ReasoningFormat == "none",
    };

    /// <summary>Asks the provider's server what it has loaded, at most <see cref="ProbeLimit"/>, and remembers the answer in <see cref="AppConfig.ServerModels"/>.</summary>
    public static async Task<ModelConfig> ProbeAsync(AppConfig app, IProviderFactory providers, string provider, CancellationToken cancellationToken)
    {
        var model = await AskAsync(providers, provider, cancellationToken);
        app.ServerModels[provider] = model;
        return model;
    }

    /// <summary>Asks every <c>single</c> provider's server at once.</summary>
    public static Task ProbeAllAsync(AppConfig app, IProviderFactory providers, CancellationToken cancellationToken) =>
        Task.WhenAll(app.Providers.Where(p => p.Value.Type == ProviderType.Single).Select(p => ProbeAsync(app, providers, p.Key, cancellationToken)));

    private static async Task<ModelConfig> AskAsync(IProviderFactory providers, string provider, CancellationToken cancellationToken)
    {
        if (providers.For(provider) is not ILoadedModelLookup server)
        {
            return ModelConfig.Offline(provider);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeLimit);
        string? listed;
        try
        {
            listed = await server.FirstListedModelAsync(timeout.Token);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ModelConfig.Offline(provider);
        }
        if (listed is null)
        {
            return ModelConfig.Offline(provider);
        }

        LoadedModelInfo? info;

        // A server that is not llama.cpp has no /props: the model is still there, with nothing reported about it.
        try
        {
            info = await server.LoadedModelAsync(timeout.Token, askSlots: true);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            info = null;
        }
        return From(provider, listed, info);
    }
}
