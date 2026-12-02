namespace KitsuneCode.Core.Providers;

public sealed class ProviderException(ProviderErrorKind kind, string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public ProviderErrorKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public bool Retryable => Kind is ProviderErrorKind.Connection or ProviderErrorKind.Server
        or ProviderErrorKind.RateLimited or ProviderErrorKind.StreamDropped;
}
