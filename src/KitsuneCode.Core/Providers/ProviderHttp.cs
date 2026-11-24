using System.Text.Json.Nodes;
using System.Text.Json;

namespace KitsuneCode.Core.Providers;

/// <summary>What the providers share about HTTP: error responses, connection failures and base URLs.</summary>
internal static class ProviderHttp
{
    const int MaxErrorText = 500;

    /// <summary>The <c>error.message</c> of an error body (or <c>error</c> when it is a string), else the body itself cut short, else null.</summary>
    public static string? ErrorMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                string? message = root["error"] switch { JsonObject error => Text(error["message"]), { } text => Text(text), _ => null };
                if (message is not null) return message;
            }
        }
        catch (JsonException) { }
        return body.Length == 0 ? null : body.Length <= MaxErrorText ? body : body[..MaxErrorText] + "…";
    }

    static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// A failure to reach the server: the connection was refused or dropped, or the connect timeout ran out (which the
    /// handler reports as a cancelled task, not as an HTTP error). A cancelled run is neither.
    /// </summary>
    public static bool IsConnectionFailure(Exception e, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && e is HttpRequestException or TaskCanceledException { InnerException: TimeoutException };

    /// <summary>Whether a base URL is an absolute http or https address.</summary>
    public static bool IsValidBaseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>How long the server asked to wait before trying again, never negative.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;
        return wait is { } w && w < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }
}
