using System.Net;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Providers;

/// <summary>What both providers do with a failed connection, an odd error body and a stream that goes quiet.</summary>
public class ProviderHttpTests
{
    private static readonly ModelRef Local = new("local", "p", "local");

    public static TheoryData<string, string> Providers => new() { { "openai", "http://127.0.0.1:1/v1" }, { "anthropic", "http://127.0.0.1:1/v1" } };

    [Fact]
    public async Task A_server_that_never_sends_the_response_headers_is_a_connection_failure_after_the_wait()
    {
        using var http = new HttpClient(new SilentServer());
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:1/v1");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ProviderHttp.SendStreamingAsync(http, message, TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(100)));

        Assert.True(ProviderHttp.IsConnectionFailure(error, CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_run_is_not_reported_as_a_header_timeout()
    {
        using var http = new HttpClient(new SilentServer());
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:1/v1");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProviderHttp.SendStreamingAsync(http, message, cancel.Token, TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    public async Task A_connect_timeout_is_a_retryable_connection_error(string kind)
    {
        var http = new FakeHttp().Throw(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())).Client();
        var error = await Failure(Provider(kind, http));
        Assert.Equal(ProviderErrorKind.Connection, error.Kind);
        Assert.True(error.Retryable);
        Assert.Contains("timed out", error.Message);
    }

    [Theory]
    [InlineData("openai", """{"error":"loading"}""")]
    [InlineData("openai", """["x"]""")]
    [InlineData("openai", "\"loading\"")]
    [InlineData("openai", """{"error":{"message":5}}""")]
    [InlineData("anthropic", """{"error":"loading"}""")]
    [InlineData("anthropic", """["x"]""")]
    [InlineData("anthropic", "\"loading\"")]
    [InlineData("anthropic", """{"error":{"message":5}}""")]
    public async Task A_503_with_an_odd_body_is_still_a_retryable_server_error(string kind, string body)
    {
        var error = await Failure(Provider(kind, new FakeHttp().Respond(HttpStatusCode.ServiceUnavailable, body).Client()));
        Assert.Equal(ProviderErrorKind.Server, error.Kind);
        Assert.True(error.Retryable);
    }

    [Theory]
    [InlineData("""{"error":"loading"}""", "loading")]
    [InlineData("""{"error":{"message":"too big"}}""", "too big")]
    [InlineData("""["a"]""", """["a"]""")]
    [InlineData("", null)]
    public void The_error_text_is_the_message_else_the_body(string body, string? expected) =>
        Assert.Equal(expected, ProviderHttp.ErrorMessage(body));

    [Fact]
    public void A_long_body_that_is_not_JSON_is_cut_before_it_reaches_the_user()
    {
        string text = ProviderHttp.ErrorMessage(new string('x', 100_000))!;
        Assert.True(text.Length < 600);
    }

    [Fact]
    public async Task A_stream_that_goes_quiet_ends_instead_of_blocking_for_ever()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync("data: {}\n\n"u8.ToArray(), TestContext.Current.CancellationToken);
        var events = Sse.ReadAsync(pipe.Reader.AsStream(), TestContext.Current.CancellationToken, TimeSpan.FromMilliseconds(200)).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await events.MoveNextAsync());
        var error = await Assert.ThrowsAsync<IOException>(async () => await events.MoveNextAsync());
        Assert.Contains("nothing", error.Message);
    }

    [Fact]
    public async Task A_cancelled_read_is_still_a_cancellation_and_not_an_idle_stream()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        using var cancel = new CancellationTokenSource();
        var events = Sse.ReadAsync(pipe.Reader.AsStream(), cancel.Token, TimeSpan.FromSeconds(30)).GetAsyncEnumerator(cancel.Token);
        var next = events.MoveNextAsync().AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task An_event_is_its_data_lines_and_a_cut_off_one_is_dropped()
    {
        var stream = new MemoryStream("""
            : keep-alive
            data: one
            data: two

            event: x
            data: three
            """.ReplaceLineEndings("\n").Select(c => (byte)c).ToArray());
        var events = new List<SseEvent>();
        await foreach (var e in Sse.ReadAsync(stream, TestContext.Current.CancellationToken))
        {
            events.Add(e);
        }

        Assert.Equal(["one\ntwo"], events.Select(e => e.Data));
    }

    private static ChatRequest Request() =>
        new(Local, new ModelConfig { Provider = "p", Id = "local", MaxOutputTokens = 1000 }, "system", [new Message { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Local, Parts = { new TextPart { Text = "hi" } } }], [], null);

    private static IChatProvider Provider(string kind, HttpClient http) => kind == "openai"
        ? new OpenAIProvider("p", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:1/v1" }, http)
        : new AnthropicProvider("p", new ProviderConfig { Type = ProviderType.Anthropic, BaseUrl = "http://127.0.0.1:1/v1" }, http);

    private static async Task<ProviderException> Failure(IChatProvider provider)
    {
        try
        {
            await foreach (var _ in provider.StreamAsync(Request(), CancellationToken.None))
            {
            }
        }
        catch (ProviderException e)
        {
            return e;
        }
        throw new InvalidOperationException("the call did not fail");
    }

    /// <summary>A server that takes the request and never answers it.</summary>
    private sealed class SilentServer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
