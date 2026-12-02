using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Providers;

/// <summary>What the providers share about HTTP: error responses, connection failures and base URLs.</summary>
internal static class ProviderHttp
{
    private const int MaxErrorText = 500;

    /// <summary>The <c>error.message</c> of an error body (or <c>error</c> when it is a string), else the body itself cut short, else null.</summary>
    public static string? ErrorMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                string? message = root["error"] switch { JsonObject error => Text(error["message"]), { } text => Text(text), _ => null };
                if (message is not null)
                {
                    return message;
                }
            }
        }
        catch (JsonException) { }
        return body.Length == 0 ? null : body.Length <= MaxErrorText ? body : body[..MaxErrorText] + "…";
    }

    /// <summary>
    /// A failure to reach the server: the connection was refused or dropped, or the connect timeout ran out (which the
    /// handler reports as a cancelled task, not as an HTTP error). A cancelled run is neither.
    /// </summary>
    public static bool IsConnectionFailure(Exception e, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && e is HttpRequestException or TaskCanceledException { InnerException: TimeoutException };

    /// <summary>
    /// Sends a streaming request and returns once the response headers are there. The server gets <paramref name="headerTimeout"/>
    /// (<see cref="Sse.IdleTimeout"/> when null) to start answering, as the stream gets to say something; one that doesn't is a connection failure.
    /// </summary>
    public static async Task<HttpResponseMessage> SendStreamingAsync(HttpClient http, HttpRequestMessage message, CancellationToken cancellationToken, TimeSpan? headerTimeout = null)
    {
        var wait = headerTimeout ?? Sse.IdleTimeout;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(wait);
        try
        {
            return await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"The server did not start answering within {wait.TotalSeconds:0.##} seconds.");
        }
    }

    /// <summary>Whether a base URL is an absolute http or https address.</summary>
    public static bool IsValidBaseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>How long the server asked to wait before trying again, never negative.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;
        return wait is { } w && w < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
