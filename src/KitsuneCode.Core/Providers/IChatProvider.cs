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
