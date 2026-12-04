using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// One streamed model call as every provider makes it: the request goes out, a failure to connect or an error status becomes a
/// <see cref="ProviderException"/> of the right kind, and the stream is read event by event until the reply is finished.
/// What the request says and how the stream's events read is the provider's own.
/// </summary>
internal sealed class ProviderPipeline(string name, string baseUrl, HttpClient http)
{
    public string BaseUrl => baseUrl;

    /// <summary>Whether an error response says the request did not fit the model's context: given the response body and the message read from it.</summary>
    public required Func<string, string, bool> IsContextOverflow { get; init; }

    /// <summary>Added to the message when nothing listens at the address.</summary>
    public string NoServerHint { get; init; } = string.Empty;

    /// <summary>The status a provider answers with when it is overloaded, when it has one of its own.</summary>
    public int? OverloadedStatus { get; init; }

    /// <summary>The provider's API key; null when it has none.</summary>
    public string? ApiKey(SecretRef? key)
    {
        try
        {
            return key?.Resolve();
        }
        catch (SecretException e)
        {
            throw new ProviderException(ProviderErrorKind.Config, $"Provider {name}: {e.Message}");
        }
    }

    /// <param name="url">Where the call goes.</param>
    /// <param name="body">Builds the request body.</param>
    /// <param name="prepare">Adds the provider's headers, the key among them.</param>
    /// <param name="reader">Reads the stream that comes back.</param>
    public async IAsyncEnumerable<ProviderEvent> StreamAsync(
        string url,
        Func<JsonObject> body,
        Action<HttpRequestMessage> prepare,
        IReplyReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body().ToJsonString(), Encoding.UTF8, "application/json"),
        };
        prepare(message);

        using var response = await SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await HttpFailureAsync(response, cancellationToken);
        }

        var stream = await OpenAsync(response, cancellationToken);
        var events = Sse.ReadAsync(stream, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (!reader.IsOver && await NextAsync(events, cancellationToken))
            {
                foreach (var item in Read(reader, events.Current.Data))
                {
                    yield return item;
                }
            }
        }
        finally
        {
            await events.DisposeAsync();
        }

        foreach (var item in reader.Rest())
        {
            yield return item;
        }

        if (!reader.IsComplete)
        {
            throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} ended before the reply finished.");
        }

        yield return reader.Finished();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        try
        {
            return await ProviderHttp.SendStreamingAsync(http, message, cancellationToken);
        }
        catch (Exception e) when (ProviderHttp.IsConnectionFailure(e, cancellationToken))
        {
            throw ConnectionFailure(e);
        }
    }

    private async Task<Stream> OpenAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(cancellationToken);
        }
        catch (Exception e) when (ProviderHttp.IsConnectionFailure(e, cancellationToken))
        {
            throw ConnectionFailure(e);
        }
    }

    private async Task<bool> NextAsync(IAsyncEnumerator<SseEvent> events, CancellationToken cancellationToken)
    {
        try
        {
            return await events.MoveNextAsync();
        }
        catch (Exception e) when (e is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} dropped before the reply finished.", inner: e);
        }
    }

    /// <summary>An event that can't be read is a retryable provider error.</summary>
    private IReadOnlyList<ProviderEvent> Read(IReplyReader reader, string data)
    {
        try
        {
            return reader.Read(data);
        }
        catch (Exception e) when (e is not ProviderException)
        {
            throw new ProviderException(ProviderErrorKind.Server, $"{name} sent a stream event that can't be read ({e.Message}).", inner: e);
        }
    }

    private ProviderException ConnectionFailure(Exception e)
    {
        if (e is TaskCanceledException)
        {
            return new ProviderException(ProviderErrorKind.Connection, $"Connection to {baseUrl} timed out.", inner: e);
        }

        bool nobodyListens = e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
            || (e as HttpRequestException)?.HttpRequestError == HttpRequestError.ConnectionError;
        string message = nobodyListens ? $"No server at {baseUrl}.{NoServerHint}" : $"Connection to {baseUrl} failed: {e.Message}";
        return new ProviderException(ProviderErrorKind.Connection, message, inner: e);
    }

    private async Task<ProviderException> HttpFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            body = string.Empty;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ProviderException(ProviderErrorKind.Auth, $"API key rejected for provider {name}.");
        }

        int status = (int)response.StatusCode;
        string detail = ProviderHttp.ErrorMessage(body) ?? $"HTTP {status}";
        var retryAfter = ProviderHttp.RetryAfter(response);
        if (status == 429)
        {
            return new ProviderException(ProviderErrorKind.RateLimited, $"{name} is rate limiting: {detail}", retryAfter);
        }

        if (status == OverloadedStatus)
        {
            return new ProviderException(ProviderErrorKind.Server, $"{name} is overloaded: {detail}", retryAfter);
        }

        if (status >= 500)
        {
            return new ProviderException(ProviderErrorKind.Server, $"{name} failed with HTTP {status}: {detail}", retryAfter);
        }

        if (IsContextOverflow(body, detail))
        {
            return new ProviderException(ProviderErrorKind.ContextOverflow, detail);
        }

        return new ProviderException(ProviderErrorKind.BadRequest, detail);
    }
}
