using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Providers;

/// <summary>What the providers read out of an HTTP error response.</summary>
static class ProviderHttp
{
    /// <summary>The <c>error.message</c> of an error body, else the body itself, else null.</summary>
    public static string? ErrorMessage(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["message"] ?? (body.Length > 0 ? body : null); }
        catch (JsonException) { return body.Length > 0 ? body : null; }
    }

    /// <summary>How long the server asked to wait before trying again, never negative.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;
        return wait is { } w && w < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }
}
