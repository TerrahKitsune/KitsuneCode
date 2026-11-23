using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools.Web;

/// <summary>
/// <c>webfetch</c>: downloads a web page and gives it to the model as markdown (or plain text). Only <c>http</c> and
/// <c>https</c>; redirects are followed up to the limit of <paramref name="http"/>'s handler (see
/// <see cref="CreateHttpClient"/>). Long results are cut by the gate like other tool output, with the full text saved.
/// </summary>
public sealed partial class WebFetchTool(HttpClient http) : ITool
{
    /// <summary>Pages larger than this are cut off before they are converted.</summary>
    public const int MaxDownloadBytes = 5 * 1024 * 1024;
    public const int MaxRedirects = 5;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public string Name => "webfetch";

    public string Description => """
        Fetch a web page and return its content as markdown (the default) or plain text.

        Usage:
        - The url must start with http:// or https://.
        - Redirects are followed. The request times out after 30 seconds.
        - HTML pages are converted to markdown; other text types (plain text, JSON, XML) are returned as they are.
        - Very long pages are cut, with the full text saved to a file you can read with the read and grep tools.
        - Use websearch, if it is offered, to find pages; use this tool to read one.
        """;

    public System.Text.Json.JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "url": { "type": "string", "description": "The page to fetch (http or https)" },
            "format": { "type": "string", "enum": ["markdown", "text"], "description": "markdown (default) or text" }
          },
          "required": ["url"]
        }
        """);

    /// <summary>The client web tools use: redirects limited, a 30 second timeout.</summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = MaxRedirects, AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = Timeout,
    };

    public async Task<ToolResult> ExecuteAsync(System.Text.Json.JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string url = ToolArgs.String(input, "url").Trim();
        string format = ToolArgs.OptionalString(input, "format") ?? "markdown";
        if (format is not ("markdown" or "text")) throw new ToolArgumentException("The parameter 'format' must be markdown or text.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return ToolResult.Error($"Only http and https URLs can be fetched: {url}");

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("KitsuneCode/1.0");
            request.Headers.Accept.ParseAdd("text/html,text/plain,application/json,application/xml;q=0.9,*/*;q=0.5");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return ToolResult.Error($"{uri} returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");

            string type = response.Content.Headers.ContentType?.MediaType ?? "";
            bool html = type is "text/html" or "application/xhtml+xml";
            if (!html && !IsText(type)) return ToolResult.Error($"{uri} is {(type.Length == 0 ? "of an unknown type" : type)}, not text, so it can't be read.");

            string body = await ReadLimitedAsync(response, cancellationToken);
            string text = html ? (format == "text" ? HtmlToText(body) : HtmlToMarkdown(body)) : body;
            return new ToolResult(text.Length == 0 ? "(The page has no text.)" : text);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolResult.Error($"Fetching {uri} timed out after {Timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException e)
        {
            return ToolResult.Error($"Could not fetch {uri}: {e.Message}");
        }
    }

    static bool IsText(string type) =>
        type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+json") || type.EndsWith("+xml")
        || type is "application/json" or "application/xml" or "application/javascript";

    static async Task<string> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length < MaxDownloadBytes && (read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            buffer.Write(chunk, 0, read);
        var encoding = Encoding.UTF8;
        if (response.Content.Headers.ContentType?.CharSet is { } charset)
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { }
        }
        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>The page as markdown, without scripts, styles and page furniture.</summary>
    public static string HtmlToMarkdown(string html)
    {
        var converter = new ReverseMarkdown.Converter(new ReverseMarkdown.Config
        {
            UnknownTags = ReverseMarkdown.Config.UnknownTagsOption.Bypass,
            GithubFlavored = true,
            RemoveComments = true,
            SmartHrefHandling = true,
        });
        return Tidy(converter.Convert(Cleaned(html).DocumentNode.OuterHtml));
    }

    /// <summary>The page's visible text, one block per line.</summary>
    public static string HtmlToText(string html)
    {
        var text = new StringBuilder();
        AppendText(Cleaned(html).DocumentNode, text);
        return Tidy(string.Join("\n", text.ToString().Split('\n').Select(line => line.Trim())));
    }

    static void AppendText(HtmlNode node, StringBuilder text)
    {
        if (node.NodeType == HtmlNodeType.Text)
        {
            text.Append(Whitespace().Replace(HtmlEntity.DeEntitize(((HtmlTextNode)node).Text), " "));
            return;
        }
        bool block = node.NodeType == HtmlNodeType.Element && node.Name is "p" or "div" or "li" or "ul" or "ol" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
            or "tr" or "table" or "pre" or "blockquote" or "title" or "br" or "section" or "article" or "header" or "footer" or "nav";
        if (block) text.Append('\n');
        foreach (var child in node.ChildNodes) AppendText(child, text);
        if (block) text.Append('\n');
    }

    static HtmlDocument Cleaned(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var node in document.DocumentNode.Descendants().Where(n => n.Name is "script" or "style" or "noscript" or "svg" or "iframe" or "template").ToList())
            node.Remove();
        return document;
    }

    static string Tidy(string text) => ExcessBlankLines().Replace(text.Replace("\r\n", "\n").Trim(), "\n\n");

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessBlankLines();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
