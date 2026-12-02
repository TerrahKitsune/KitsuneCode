using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KitsuneCode.Tests.Providers;

/// <summary>
/// A server like llama.cpp on a free loopback port, for tests that run kc itself: <c>/v1/models</c> lists <see cref="Loaded"/>, <c>/props</c>
/// answers <see cref="Props"/>, and <c>/v1/chat/completions</c> streams the reply "ok". Every path asked is kept.
/// </summary>
internal sealed class FakeModelServer : IDisposable
{
    private readonly HttpListener _http = new();

    public FakeModelServer()
    {
        int port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}/v1";
        _http.Prefixes.Add($"http://127.0.0.1:{port}/");
        _http.Start();
        _ = Task.Run(ServeAsync, CancellationToken.None);
    }

    /// <summary>The id <c>/v1/models</c> lists; null lists none.</summary>
    public string? Loaded { get; set; } = "qwen3.8";
    public string Props { get; set; } = "{}";
    public ConcurrentQueue<string> Asked { get; } = new();
    public string BaseUrl { get; }

    /// <summary>A loopback port nothing listens on.</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose() => _http.Close();

    private async Task ServeAsync()
    {
        while (_http.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _http.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            string path = context.Request.Url!.AbsolutePath;
            Asked.Enqueue(path);
            var (status, type, body) = path switch
            {
                "/v1/models" => (200, "application/json", Loaded is null ? """{"object":"list","data":[]}""" : $$"""{"object":"list","data":[{"id":"{{Loaded.Replace("\\", "\\\\")}}","object":"model"}]}"""),
                "/props" => (200, "application/json", Props),
                "/v1/chat/completions" => (200, "text/event-stream",
                    "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1}}\n\n" +
                    "data: [DONE]\n\n"),
                _ => (404, "text/plain", "not found"),
            };
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = type;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        }
    }
}
