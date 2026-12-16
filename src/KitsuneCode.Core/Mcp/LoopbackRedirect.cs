using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// Catches the browser's redirect at the end of a sign-in: listens on <c>http://127.0.0.1:&lt;port&gt;/callback</c> for the request that
/// carries <c>code</c> or <c>error</c>, and answers it with a page that says the tab can be closed.
/// </summary>
internal sealed class LoopbackRedirect : IDisposable
{
    private readonly HttpListener _listener;

    private LoopbackRedirect(HttpListener listener) => _listener = listener;

    /// <summary>The redirect URI a client registers with for <paramref name="port"/>.</summary>
    public static Uri UriOf(int port) => new($"http://127.0.0.1:{port}/callback");

    /// <summary>A port nothing listens on now.</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    /// <summary>Starts listening on <paramref name="port"/>; null when another program has it.</summary>
    public static LoopbackRedirect? TryStart(int port)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/callback/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException)
        {
            listener.Close();
            return null;
        }

        return new LoopbackRedirect(listener);
    }

    /// <summary>Waits for the redirect. Requests without <c>code</c> or <c>error</c> are turned away and the wait goes on.</summary>
    public async Task<LoopbackAnswer> WaitAsync(string server, CancellationToken cancellationToken)
    {
        // GetContextAsync takes no token: closing the listener ends the wait.
        using var stop = cancellationToken.Register(_listener.Close);
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var query = context.Request.QueryString;
            var answer = new LoopbackAnswer(query["code"], query["state"], query["iss"], query["error"]);
            if (answer.Code is null && answer.Error is null)
            {
                await RespondAsync(context, HttpStatusCode.BadRequest, "This is not a sign-in answer.");
                continue;
            }

            string page = answer.Error is null
                ? $"Signed in to {server}, you can close this tab."
                : $"Signing in to {server} did not finish ({answer.Error}). You can close this tab.";
            await RespondAsync(context, HttpStatusCode.OK, page);
            return answer;
        }
    }

    public void Dispose() => _listener.Close();

    private static async Task RespondAsync(HttpListenerContext context, HttpStatusCode status, string text)
    {
        string html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>KitsuneCode</title></head><body><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
        byte[] body = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
    }
}
