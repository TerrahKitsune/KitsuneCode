using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools.Web;

/// <summary>One search hit: what the model gets for it.</summary>
public sealed record SearchResult(string Title, string Url, string Snippet);

/// <summary>A web search service. Tavily is the first; others (SearXNG…) can be added behind this.</summary>
public interface ISearchProvider
{
    /// <summary>Failures throw <see cref="SearchException"/> with a message that is safe to show (it never holds the key).</summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken);
}

public sealed class SearchException(string message) : Exception(message);

/// <summary>Tavily's search API: <c>POST /search</c> with the key as a bearer token.</summary>
public sealed class TavilySearchProvider(SecretRef apiKey, HttpClient http, string endpoint = "https://api.tavily.com/search") : ISearchProvider
{
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken)
    {
        string key;
        try { key = apiKey.Resolve(); }
        catch (SecretException e) { throw new SearchException($"Search is not set up: {e.Message}"); }

        var body = new JsonObject { ["query"] = query, ["max_results"] = maxResults };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new SearchException("The search API key was rejected by Tavily.");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new SearchException("Tavily is rate limiting searches; try again later.");
            if (!response.IsSuccessStatusCode)
                throw new SearchException($"Tavily returned HTTP {(int)response.StatusCode}.");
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

    static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>The results of a Tavily response: title, URL and the content snippet of each.</summary>
    public static IReadOnlyList<SearchResult> Parse(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { throw new SearchException("Tavily sent a reply that is not JSON."); }
        if (root?["results"] is not JsonArray results) return [];
        return [.. results.OfType<JsonObject>().Select(r => new SearchResult(Text(r["title"]), Text(r["url"]), Text(r["content"])))];
    }
}

/// <summary><c>websearch</c>: results as title, URL and snippet. Only offered when <c>config.json</c> names a provider.</summary>
public sealed class WebSearchTool(ISearchProvider provider) : ITool
{
    public const int DefaultResults = 5;
    public const int MaxResults = 20;

    public const string ToolName = "websearch";
    public string Name => ToolName;

    public string Description => """
        Search the web and return the best matches, each as a title, URL and short snippet.

        Usage:
        - Use it for current information or documentation you don't have.
        - maxResults is how many matches to return (default 5, at most 20).
        - To read a result in full, pass its URL to the webfetch tool.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "What to search for" },
            "maxResults": { "type": "integer", "description": "How many results to return (default 5, at most 20)" }
          },
          "required": ["query"]
        }
        """);

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string query = ToolArgs.String(input, "query").Trim();
        if (query.Length == 0) throw new ToolArgumentException("The parameter 'query' is empty.");
        int max = Math.Clamp(ToolArgs.OptionalInt(input, "maxResults") ?? DefaultResults, 1, MaxResults);
        try
        {
            var results = await provider.SearchAsync(query, max, cancellationToken);
            return new ToolResult(results.Count == 0 ? $"No results for \"{query}\"." : Format(results));
        }
        catch (SearchException e)
        {
            return ToolResult.Error(e.Message);
        }
    }

    public static string Format(IReadOnlyList<SearchResult> results) =>
        string.Join("\n\n", results.Select((r, i) => $"{i + 1}. {r.Title}\n   {r.Url}\n   {r.Snippet.ReplaceLineEndings(" ")}"));
}
