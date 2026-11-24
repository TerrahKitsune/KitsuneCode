using System.Net.Http.Headers;
using System.Text.Json;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>The ids a provider lists, or why it didn't.</summary>
public sealed record ModelList(IReadOnlyList<string>? Ids, string? Problem);

/// <summary>
/// <c>GET {baseUrl}/models</c> with the provider's own authentication (<c>openai</c>: a Bearer key; <c>anthropic</c>: <c>x-api-key</c> and
/// <c>anthropic-version</c>). Many providers have no list, or a partial one: the answer is the ids and nothing else, and a failure is a
/// reason without the key in it.
/// </summary>
public static class ModelLister
{
    public static async Task<ModelList> ListAsync(HttpClient http, ProviderConfig provider, CancellationToken cancellationToken)
    {
        string baseUrl = (provider.BaseUrl ?? (provider.Type == ProviderType.Anthropic ? "https://api.anthropic.com/v1" : "")).TrimEnd('/');
        if (baseUrl.Length == 0) return new ModelList(null, "the provider has no base URL");
        if (!ProviderHttp.IsValidBaseUrl(baseUrl)) return new ModelList(null, "the base URL must start with http:// or https://");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, provider.Type == ProviderType.Anthropic ? baseUrl + "/models?limit=1000" : baseUrl + "/models");
            if (provider.ApiKey is { } key)
            {
                string value = key.Resolve();
                if (provider.Type == ProviderType.Anthropic) request.Headers.Add("x-api-key", value);
                else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
            }
            if (provider.Type == ProviderType.Anthropic) request.Headers.Add("anthropic-version", AnthropicProvider.ApiVersion);
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new ModelList(null, $"HTTP {(int)response.StatusCode}");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return new ModelList(null, "the answer has no model list");
            var ids = data.EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null).OfType<string>().Order(StringComparer.Ordinal).ToList();
            return new ModelList(ids, null);
        }
        catch (SecretException e) { return new ModelList(null, e.Message); }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new ModelList(null, e is OperationCanceledException ? "timed out" : e.GetType().Name);
        }
    }
}
