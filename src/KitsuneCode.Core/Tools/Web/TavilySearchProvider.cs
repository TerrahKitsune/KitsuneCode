using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools.Web;

/// <summary>Tavily's search API: <c>POST /search</c> with the key as a bearer token.</summary>
public sealed class TavilySearchProvider(SecretRef apiKey, HttpClient http, string endpoint = "https://api.tavily.com/search") : ISearchProvider
{
    /// <summary>The results of a Tavily response: title, URL and the content snippet of each.</summary>
    public static IReadOnlyList<SearchResult> Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new SearchException("Tavily sent a reply that is not JSON.");
        }
        if (root?["results"] is not JsonArray results)
        {
            return [];
        }

        return [.. results.OfType<JsonObject>().Select(r => new SearchResult(Text(r["title"]), Text(r["url"]), Text(r["content"])))];
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken)
    {
        string key;
        try
        {
            key = apiKey.Resolve();
        }
        catch (SecretException e)
        {
            throw new SearchException($"Search is not set up: {e.Message}");
        }

        var body = new JsonObject { ["query"] = query, ["max_results"] = maxResults };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new SearchException("The search API key was rejected by Tavily.");
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new SearchException("Tavily is rate limiting searches; try again later.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SearchException($"Tavily returned HTTP {(int)response.StatusCode}.");
            }

            return Parse(text);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SearchException("The search timed out.");
        }
        catch (HttpRequestException e)
        {
            throw new SearchException($"Could not reach Tavily: {e.Message}");
        }
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
}
