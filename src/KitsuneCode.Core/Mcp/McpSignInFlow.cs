using KitsuneCode.Core.Logging;
using ModelContextProtocol.Authentication;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// The OAuth side of one connect of an http server: the SDK's options, with the tokens kept in the server's <c>oauth\</c> file and
/// the browser step through the sign-in seam and a loopback redirect. A sign-in only happens while the connect that built it may
/// open a browser; a token the server refuses later, mid-call, ends that call instead (the next connect can sign in).
/// </summary>
internal sealed class McpSignInFlow(string server, string url, McpOAuthStore store, IMcpSignIn? signIn, bool maySignIn, CancellationTokenSource connectTimeout, TimeSpan connectLimit, TimeSpan signInLimit, FileLog log)
{
    private bool _maySignIn = maySignIn && signIn is not null;

    public McpSignInOutcome Outcome { get; private set; }

    /// <summary>Whether the browser step is under way, so the connect's time is the sign-in's.</summary>
    public bool SigningIn { get; private set; }

    /// <summary>The options for the transport: the redirect port saved with the server's sign-in, else a free one.</summary>
    public ClientOAuthOptions ClientOptions()
    {
        int port = store.Read(server, url)?.RedirectPort ?? LoopbackRedirect.FreePort();
        return new ClientOAuthOptions
        {
            RedirectUri = LoopbackRedirect.UriOf(port),
            AuthorizationCallbackHandler = (context, ct) => SignInAsync(context, port, ct),
            TokenCache = new McpOAuthTokenCache(store, server, url, port),
            DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "KitsuneCode" },
        };
    }

    /// <summary>Called when the connect is over: from then on a refused token is not signed in again on this transport.</summary>
    public void Close() => _maySignIn = false;

    /// <summary>The time for the sign-in ran out while the browser was open.</summary>
    public void GaveUp() => Refused(McpSignInOutcome.NotFinished, "the sign-in was not finished in time");

    /// <summary>
    /// Whether a sign-in link from the server may be handed to the browser: <c>https</c>, or <c>http</c> on this machine. Any other
    /// scheme (<c>file:</c>, an app's own link) would make the shell run something chosen by the server.
    /// </summary>
    internal static bool MayOpen(Uri link) =>
        link.IsAbsoluteUri && (link.Scheme == Uri.UriSchemeHttps || (link.Scheme == Uri.UriSchemeHttp && link.IsLoopback));

    private async Task<AuthorizationResult?> SignInAsync(AuthorizationCallbackContext context, int port, CancellationToken cancellationToken)
    {
        if (!_maySignIn)
        {
            throw Refused(McpSignInOutcome.NotHere, "it needs a sign-in, which can't be started here");
        }

        if (!MayOpen(context.AuthorizationUri))
        {
            throw Refused(McpSignInOutcome.NotFinished, $"the sign-in link is not https, so it was not opened ({context.AuthorizationUri.Scheme}://{context.AuthorizationUri.Host})");
        }

        using var redirect = LoopbackRedirect.TryStart(port) ?? throw Refused(McpSignInOutcome.PortBusy, $"the sign-in port {port} is taken");
        SigningIn = true;
        connectTimeout.CancelAfter(signInLimit);
        log.Write($"mcp {server}: signing in in the browser");
        if (!await signIn!.OpenBrowserAsync(server, context.AuthorizationUri, cancellationToken))
        {
            throw Refused(McpSignInOutcome.NotHere, "it needs a sign-in, which can't be started here");
        }

        var answer = await redirect.WaitAsync(server, cancellationToken);
        if (answer.Error is { } error)
        {
            throw Refused(McpSignInOutcome.NotFinished, $"the sign-in ended with {error}");
        }

        SigningIn = false;
        connectTimeout.CancelAfter(connectLimit);
        log.Write($"mcp {server}: signed in");
        return new AuthorizationResult { Code = answer.Code, State = answer.State, Iss = answer.Iss };
    }

    private McpSignInException Refused(McpSignInOutcome outcome, string why)
    {
        Outcome = outcome;
        SigningIn = false;
        log.Write($"mcp {server}: {why}");
        return new McpSignInException($"MCP server {server}: {why}.");
    }
}
