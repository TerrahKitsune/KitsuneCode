using System.Net.Http.Headers;
using System.Text.Json;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// DeepSeek's <c>GET /user/balance</c>: <c>is_available</c> and one entry per currency in <c>balance_infos</c>, of which the
/// <c>total_balance</c> is kept. <paramref name="address"/> replaces the provider's fixed address (tests).
/// </summary>
public sealed class DeepSeekAccount(string name, ProviderConfig provider, HttpClient http, string? address = null) : IAccountReader
{
    private readonly string _address = (address ?? provider.Address ?? ProviderConfig.DeepSeekAddress).TrimEnd('/');

    public async Task<AccountBalance> ReadAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _address + "/user/balance");
        if (provider.ApiKey is { } key)
        {
            try
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Resolve());
            }
            catch (SecretException e)
            {
                throw new AccountException($"{name}: {e.Message}");
            }
        }
        string body;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new AccountException($"{name}: the balance request failed with HTTP {(int)response.StatusCode}");
            }

            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new AccountException($"{name}: the balance request failed: {e.Message}", e);
        }
        return Parse(name, body);
    }

    private static AccountBalance Parse(string name, string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (!root.TryGetProperty("is_available", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("balance_infos", out var infos) || infos.ValueKind != JsonValueKind.Array)
            {
                throw new AccountException($"{name}: the balance answer has no is_available or balance_infos");
            }

            var amounts = infos.EnumerateArray()
                .Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String
                    && i.TryGetProperty("total_balance", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(i => new BalanceAmount(i.GetProperty("currency").GetString()!, i.GetProperty("total_balance").GetString()!))
                .ToList();
            return new AccountBalance(available.GetBoolean(), amounts);
        }
        catch (JsonException e)
        {
            throw new AccountException($"{name}: the balance answer is not JSON", e);
        }
    }
}
