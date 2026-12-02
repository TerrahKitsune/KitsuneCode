using System.Text.Json;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools.Web;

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

    public static string Format(IReadOnlyList<SearchResult> results) =>
        string.Join("\n\n", results.Select((r, i) => $"{i + 1}. {r.Title}\n   {r.Url}\n   {r.Snippet.ReplaceLineEndings(" ")}"));

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string query = ToolArgs.String(input, "query").Trim();
        if (query.Length == 0)
        {
            throw new ToolArgumentException("The parameter 'query' is empty.");
        }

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
}
