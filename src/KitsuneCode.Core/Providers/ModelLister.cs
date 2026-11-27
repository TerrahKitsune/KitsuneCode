using System.Net.Http.Headers;
using System.Text.Json;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>What a provider's list says about one model; a value is null when the list has no such field.</summary>
public sealed record ListedModel(int? ContextWindow, int? MaxOutputTokens, bool? Vision, IReadOnlyList<string>? ReasoningLevels = null, string? DefaultLevel = null);

/// <summary>The ids a provider lists with what it says about each, or why it didn't.</summary>
public sealed record ModelList(IReadOnlyList<string>? Ids, string? Problem, IReadOnlyDictionary<string, ListedModel>? Details = null);

/// <summary>
/// <c>GET {baseUrl}/models</c> with the provider's own authentication (<c>openai</c>: a Bearer key; <c>anthropic</c>: <c>x-api-key</c> and
/// <c>anthropic-version</c>). Many providers have no list, or a partial one. Some say more than the id (the context window, the output
/// limit, whether the model takes images), under names that differ by provider; what is there is kept. A failure is a reason without the
/// key in it.
/// </summary>
public static class ModelLister
{
    public static async Task<ModelList> ListAsync(HttpClient http, ProviderConfig provider, CancellationToken cancellationToken)
    {
        string baseUrl = (provider.Address ?? (provider.Type == ProviderType.Anthropic ? "https://api.anthropic.com/v1" : "")).TrimEnd('/');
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
            // No list at the address is as often a wrong address as a provider without a list, so it says where it looked.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return new ModelList(null, $"HTTP 404 at {baseUrl}/models; the address may be wrong");
            if (!response.IsSuccessStatusCode) return new ModelList(null, $"HTTP {(int)response.StatusCode}");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return new ModelList(null, "the answer has no model list");
            var ids = data.EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null).OfType<string>().Order(StringComparer.Ordinal).ToList();
            var details = data.EnumerateArray()
                .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .GroupBy(m => m.GetProperty("id").GetString()!)
                .ToDictionary(g => g.Key, g => Details(g.First()));
            return new ModelList(ids, null, details);
        }
        catch (SecretException e) { return new ModelList(null, e.Message); }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new ModelList(null, e is OperationCanceledException ? "timed out" : e.GetType().Name);
        }
    }

    // DeepSeek names them context_window, max_output_tokens, input_modalities and effort; Anthropic max_input_tokens and max_tokens.
    static ListedModel Details(JsonElement model) => new(
        Whole(model, "context_window") ?? Whole(model, "max_input_tokens"),
        Whole(model, "max_output_tokens") ?? Whole(model, "max_tokens"),
        model.TryGetProperty("input_modalities", out var inputs) && inputs.ValueKind == JsonValueKind.Array
            ? inputs.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.String && i.GetString() == "image")
            : null,
        Levels(model),
        model.TryGetProperty("effort", out var level) && level.ValueKind == JsonValueKind.Object && level.TryGetProperty("default_level", out var named) && named.ValueKind == JsonValueKind.String
            ? named.GetString()
            : null);

    static IReadOnlyList<string>? Levels(JsonElement model)
    {
        if (!model.TryGetProperty("effort", out var effort) || effort.ValueKind != JsonValueKind.Object) return null;
        if (!effort.TryGetProperty("supported_levels", out var levels) || levels.ValueKind != JsonValueKind.Array) return null;
        var names = levels.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).Where(l => l.Length > 0).ToList();
        return names.Count > 0 ? names : null;
    }

    static int? Whole(JsonElement model, string field) =>
        model.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number > 0 ? number : null;
}
