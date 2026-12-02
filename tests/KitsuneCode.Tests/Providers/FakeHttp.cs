using System.Net;
using System.Text;

namespace KitsuneCode.Tests.Providers;

/// <summary>An HTTP handler that answers from a queue of canned responses and keeps the request bodies.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public List<string> Bodies { get; } = [];
    public List<HttpRequestMessage> Requests { get; } = [];

    public FakeHttp Respond(HttpStatusCode status, string body, string mediaType = "application/json", Action<HttpResponseMessage>? configure = null)
    {
        _responses.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
            configure?.Invoke(response);
            return response;
        });
        return this;
    }

    public FakeHttp Sse(string body) => Respond(HttpStatusCode.OK, body, "text/event-stream");

    public FakeHttp Fixture(string name) => Sse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    public FakeHttp Throw(Exception error)
    {
        _responses.Enqueue(() => throw error);
        return this;
    }

    public HttpClient Client() => new(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
        return _responses.Count > 0 ? _responses.Dequeue()() : throw new InvalidOperationException("no canned response left");
    }
}
