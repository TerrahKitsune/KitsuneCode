using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

public static class AccountReaders
{
    /// <summary>How long a read may take: one short request, never more.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>The reader for a provider's account, or null for a type without one (<c>openai</c>, <c>anthropic</c>, <c>single</c>).</summary>
    public static IAccountReader? For(string name, ProviderConfig provider, HttpClient http) =>
        provider.Type == ProviderType.DeepSeek ? new DeepSeekAccount(name, provider, http) : null;

    /// <summary>Reads within <see cref="Limit"/> (or <paramref name="limit"/>); null and the reason when it can't.</summary>
    public static async Task<(AccountBalance? Balance, string? Problem)> TryReadAsync(IAccountReader reader, CancellationToken cancellationToken, TimeSpan? limit = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit ?? Limit);
        try
        {
            return (await reader.ReadAsync(timeout.Token), null);
        }
        catch (AccountException e)
        {
            return (null, e.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "timed out");
        }
    }
}
