using System.Net.Http.Headers;
using System.Text.Json;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>A vendor account's balance as its API reports it: whether it is enough to make calls, and the total per currency.</summary>
public sealed record AccountBalance(bool Available, IReadOnlyList<BalanceAmount> Amounts)
{
    /// <summary>For the status bar and <c>kc providers</c>: <c>balance $8.42</c>, <c>balance $8.42, ¥110.00</c>.</summary>
    public string Text => "balance " + (Amounts.Count == 0 ? "?" : string.Join(", ", Amounts.Select(a => a.Shown)));
}

/// <summary>One currency's total, as the API wrote it (a string, so nothing is rounded).</summary>
public sealed record BalanceAmount(string Currency, string Total)
{
    public string Shown => Currency switch { "USD" => "$" + Total, "CNY" => "¥" + Total, _ => $"{Total} {Currency}" };
}

/// <summary>Why an account could not be read; the message names no key.</summary>
public sealed class AccountException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Reads a vendor account. Apart from the chat code: a provider type with an account endpoint has one; the others have none.</summary>
public interface IAccountReader
{
    /// <summary>Throws <see cref="AccountException"/> when the account can't be read.</summary>
    Task<AccountBalance> ReadAsync(CancellationToken cancellationToken);
}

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
        try { return (await reader.ReadAsync(timeout.Token), null); }
        catch (AccountException e) { return (null, e.Message); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (null, "timed out"); }
    }
}

/// <summary>
/// DeepSeek's <c>GET /user/balance</c>: <c>is_available</c> and one entry per currency in <c>balance_infos</c>, of which the
/// <c>total_balance</c> is kept. <paramref name="address"/> replaces the provider's fixed address (tests).
/// </summary>
public sealed class DeepSeekAccount(string name, ProviderConfig provider, HttpClient http, string? address = null) : IAccountReader
{
    readonly string _address = (address ?? provider.Address ?? ProviderConfig.DeepSeekAddress).TrimEnd('/');

    public async Task<AccountBalance> ReadAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _address + "/user/balance");
        if (provider.ApiKey is { } key)
        {
            try { request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Resolve()); }
            catch (SecretException e) { throw new AccountException($"{name}: {e.Message}"); }
        }
        string body;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new AccountException($"{name}: the balance request failed with HTTP {(int)response.StatusCode}");
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException e) { throw new AccountException($"{name}: the balance request failed: {e.Message}", e); }
        return Parse(name, body);
    }

    static AccountBalance Parse(string name, string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (!root.TryGetProperty("is_available", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array)
                throw new AccountException($"{name}: the balance answer has no is_available or balance_infos");
            var amounts = infos.EnumerateArray()
                .Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String
                    && i.TryGetProperty("total_balance", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(i => new BalanceAmount(i.GetProperty("currency").GetString()!, i.GetProperty("total_balance").GetString()!))
                .ToList();
            return new AccountBalance(available.GetBoolean(), amounts);
        }
        catch (JsonException e) { throw new AccountException($"{name}: the balance answer is not JSON", e); }
    }
}
