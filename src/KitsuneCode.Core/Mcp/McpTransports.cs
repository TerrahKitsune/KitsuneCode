using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Processes;
using ModelContextProtocol.Client;

namespace KitsuneCode.Core.Mcp;

/// <summary>How a server is reached, built from its settings: a process to start for <c>stdio</c>, a URL for <c>http</c>.</summary>
internal static class McpTransports
{
    public static IClientTransport For(McpConnection server, string folder, string? scratchpad, FileLog log, McpSignInFlow signIn)
    {
        return server.Config.Type == McpTransport.Http ? Http(server, signIn) : Stdio(server, folder, scratchpad, log);
    }

    /// <summary>Whether a server is started with the working folder in its arguments or environment, so a new folder needs a new start.</summary>
    public static bool UsesFolder(McpServerConfig settings) =>
        settings.Args.Concat(settings.Env.Values).Any(value => value.Contains(McpServers.FolderTag, StringComparison.Ordinal));

    /// <summary>Fills in <see cref="McpServers.FolderTag"/> and <see cref="McpServers.ScratchpadTag"/>; a scratchpad tag in a session without one is an error.</summary>
    public static string ExpandSessionTags(string text, string folder, string? scratchpad)
    {
        if (text.Contains(McpServers.ScratchpadTag, StringComparison.Ordinal) && scratchpad is null)
        {
            throw new InvalidOperationException($"{McpServers.ScratchpadTag} is used, but this session has no scratchpad.");
        }

        return text.Replace(McpServers.FolderTag, folder, StringComparison.Ordinal).Replace(McpServers.ScratchpadTag, scratchpad, StringComparison.Ordinal);
    }

    private static HttpClientTransport Http(McpConnection server, McpSignInFlow signIn)
    {
        var settings = server.Config;
        string url = EnvReference.Expand(settings.Url!);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint))
        {
            throw new SecretException($"The url of MCP server {server.Name} is not an absolute URL once {{env:…}} is filled in ({settings.Url}).");
        }

        var options = new HttpClientTransportOptions
        {
            Name = server.Name,
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = settings.Headers.ToDictionary(h => h.Key, h => EnvReference.Expand(h.Value)),
            OAuth = signIn.ClientOptions(),
        };

        return new HttpClientTransport(options, new HttpClient(new ContentLengthHandler()) { Timeout = Timeout.InfiniteTimeSpan }, ownsHttpClient: true);
    }

    private static StdioClientTransport Stdio(McpConnection server, string folder, string? scratchpad, FileLog log)
    {
        var settings = server.Config;
        var env = new Dictionary<string, string?>();
        foreach (var name in server.EnvRemove)
        {
            env[name] = null;
        }

        env[ToolProcess.Variable] = "1";
        foreach (var (name, value) in settings.Env)
        {
            env[name] = EnvReference.Expand(ExpandSessionTags(value, folder, scratchpad));
        }

        return new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = server.Name,
            Command = KitsunePaths.Expand(EnvReference.Expand(settings.Command!)),
            Arguments = [.. settings.Args.Select(a => KitsunePaths.Expand(EnvReference.Expand(ExpandSessionTags(a, folder, scratchpad))))],
            WorkingDirectory = folder,
            EnvironmentVariables = env,
            StandardErrorLines = line => log.Write($"mcp {server.Name} stderr: {line}"),
        });
    }

    /// <summary>
    /// Sends request bodies with a Content-Length instead of chunked: the mGBA server can't read chunked requests, and
    /// the SDK then reports "response completed without a reply".
    /// </summary>
    private sealed class ContentLengthHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is { } content)
            {
                await content.LoadIntoBufferAsync(cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
