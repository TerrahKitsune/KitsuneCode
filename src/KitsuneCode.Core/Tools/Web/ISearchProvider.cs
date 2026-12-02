namespace KitsuneCode.Core.Tools.Web;

/// <summary>A web search service. Tavily is the first; others (SearXNG…) can be added behind this.</summary>
public interface ISearchProvider
{
    /// <summary>Failures throw <see cref="SearchException"/> with a message that is safe to show (it never holds the key).</summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken);
}
