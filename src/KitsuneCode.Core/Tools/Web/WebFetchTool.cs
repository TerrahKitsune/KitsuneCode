using System.Net;
using System.Net.Sockets;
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
public sealed partial class WebFetchTool(HttpClient http, TimeSpan? timeout = null) : ITool
{
    /// <summary>Pages larger than this are cut off before they are converted.</summary>
    public const int MaxDownloadBytes = 5 * 1024 * 1024;
    public const int MaxRedirects = 5;

    /// <summary>Deeper pages are refused: converting one takes a stack frame per level.</summary>
    public const int MaxNesting = 500;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public string Name => "webfetch";

    public string Description => """
        Fetch a web page and return its content as markdown (the default) or plain text.

        Usage:
        - The url must start with http:// or https://.
        - Redirects are followed. The request times out after 30 seconds.
        - Only public sites are reached: addresses on this machine or a private network (localhost, 192.168.x.x, 169.254.x.x) are refused.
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

    /// <summary>The client web tools use: redirects limited, a 30 second timeout, and connections only to public addresses (redirects included).</summary>
    public static HttpClient CreateHttpClient() => new(CreateHandler()) { Timeout = Timeout };

    /// <summary>
    /// Connects directly, never through a proxy: the address check runs on the page's own host, not on a proxy's. Cookies are not kept
    /// from one fetch to the next.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = true, MaxAutomaticRedirections = MaxRedirects, AutomaticDecompression = DecompressionMethods.All,
        UseProxy = false, UseCookies = false,
        ConnectCallback = ConnectToPublicAddressAsync,
    };

    /// <summary>False for loopback, private, link-local (cloud metadata included), shared, multicast and unspecified addresses.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (EmbeddedIPv4(address) is { } embedded)
        {
            return IsPublic(embedded);
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || (address.GetAddressBytes()[0] & 0xFE) == 0xFC);
        }

        var b = address.GetAddressBytes();
        return !(b[0] == 0 || b[0] == 10 || b[0] >= 224
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 198 && b[1] is 18 or 19));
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

    public async Task<ToolResult> ExecuteAsync(System.Text.Json.JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string url = ToolArgs.String(input, "url").Trim();
        string format = ToolArgs.OptionalString(input, "format") ?? "markdown";
        if (format is not ("markdown" or "text"))
        {
            throw new ToolArgumentException("The parameter 'format' must be markdown or text.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return ToolResult.Error($"Only http and https URLs can be fetched: {url}");
        }

        // HttpClient.Timeout ends at the response headers; this one also covers a body that trickles in.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("KitsuneCode/1.0");
            request.Headers.Accept.ParseAdd("text/html,text/plain,application/json,application/xml;q=0.9,*/*;q=0.5");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                return ToolResult.Error($"{uri} returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            string type = (response.Content.Headers.ContentType?.MediaType ?? string.Empty).ToLowerInvariant();
            bool html = type is "text/html" or "application/xhtml+xml";
            if (!html && !IsText(type))
            {
                return ToolResult.Error($"{uri} is {(type.Length == 0 ? "of an unknown type" : type)}, not text, so it can't be read.");
            }

            var (body, cut) = await ReadLimitedAsync(response, limit.Token);
            string text = html ? (format == "text" ? HtmlToText(body) : HtmlToMarkdown(body)) : body;
            if (cut)
            {
                text += $"\n\n(The page is larger than {MaxDownloadBytes / (1024 * 1024)} MB; only the start was downloaded.)";
            }

            return new ToolResult(text.Length == 0 ? "(The page has no text.)" : text);
        }
        catch (InvalidDataException e)
        {
            return ToolResult.Error($"{uri}: {e.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolResult.Error($"Fetching {uri} timed out after {(timeout ?? Timeout).TotalSeconds:0.##} seconds.");
        }
        catch (HttpRequestException e)
        {
            return ToolResult.Error($"Could not fetch {uri}: {e.Message}");
        }
    }

    /// <summary>Connects to a public address of the host. The address is the one checked, so a name that resolves elsewhere between check and connect gains nothing.</summary>
    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host;
        var resolved = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = resolved.Where(IsPublic).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException($"{host} is on this machine or a private network; webfetch only reaches public sites.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The IPv4 address an IPv6 one carries, for the forms that reach an IPv4 host: IPv4-compatible (<c>::a.b.c.d</c>), NAT64 (<c>64:ff9b::/96</c>) and 6to4 (<c>2002::/16</c>).</summary>
    private static IPAddress? EmbeddedIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }

        var b = address.GetAddressBytes();
        bool Zeros(int from, int to) => b.AsSpan(from, to - from).IndexOfAnyExcept((byte)0) < 0;
        if (Zeros(0, 12) && !(Zeros(12, 15) && b[15] <= 1))
        {
            return new IPAddress(b[12..16]); // ::1 and :: are the loopback and unspecified addresses
        }

        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && Zeros(4, 12))
        {
            return new IPAddress(b[12..16]);
        }

        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return new IPAddress(b[2..6]);
        }

        return null;
    }

    private static bool IsText(string type) =>
        type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+json") || type.EndsWith("+xml")
        || type is "application/json" or "application/xml" or "application/javascript";

    private static async Task<(string Text, bool Cut)> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length < MaxDownloadBytes && (read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
        }

        bool cut = buffer.Length >= MaxDownloadBytes && await stream.ReadAsync(chunk.AsMemory(0, 1), cancellationToken) > 0;
        var encoding = Encoding.UTF8;
        if (response.Content.Headers.ContentType?.CharSet is { } charset)
        {
            try
            {
                encoding = Text.LegacyEncodings.Get(charset.Trim('"'));
            }
            catch (ArgumentException) { }
        }
        return (encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), cut);
    }

    private static void AppendText(HtmlNode node, StringBuilder text)
    {
        if (node.NodeType == HtmlNodeType.Text)
        {
            text.Append(Whitespace().Replace(HtmlEntity.DeEntitize(((HtmlTextNode)node).Text), " "));
            return;
        }
        bool block = node.NodeType == HtmlNodeType.Element && node.Name is "p" or "div" or "li" or "ul" or "ol" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
            or "tr" or "table" or "pre" or "blockquote" or "title" or "br" or "section" or "article" or "header" or "footer" or "nav";
        if (block)
        {
            text.Append('\n');
        }

        foreach (var child in node.ChildNodes)
        {
            AppendText(child, text);
        }

        if (block)
        {
            text.Append('\n');
        }
    }

    private static HtmlDocument Cleaned(string html)
    {
        var document = new HtmlDocument { OptionMaxNestedChildNodes = MaxNesting };
        try
        {
            document.LoadHtml(html);
        }
        catch (Exception e) when (e.Message.Contains("nested"))
        {
            throw new InvalidDataException($"The page is nested more than {MaxNesting} levels deep, which is too deep to convert.");
        }
        foreach (var node in document.DocumentNode.Descendants().Where(n => n.Name is "script" or "style" or "noscript" or "svg" or "iframe" or "template").ToList())
        {
            node.Remove();
        }

        return document;
    }

    private static string Tidy(string text) => ExcessBlankLines().Replace(text.Replace("\r\n", "\n").Trim(), "\n\n");

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessBlankLines();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
