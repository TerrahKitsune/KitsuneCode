namespace KitsuneCode.Core.Tools.Web;

/// <summary>One search hit: what the model gets for it.</summary>
public sealed record SearchResult(string Title, string Url, string Snippet);
