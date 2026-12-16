using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Mcp;

/// <summary>
/// An MCP server behind the MCP authorization flow, in-process: an endpoint at <c>/mcp</c> that answers 401 with a
/// <c>resource_metadata</c> challenge until it gets a bearer token it issued, the protected-resource and authorization-server metadata,
/// dynamic registration, authorize (which redirects at once, as a person who signs in would), token (code and refresh, rotating the
/// refresh token) and revocation. <see cref="Browser"/> stands in for the browser.
/// </summary>
internal sealed class FakeOAuthServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;
    private readonly ConcurrentDictionary<string, string> _codes = new();
    private readonly ConcurrentDictionary<string, bool> _accessTokens = new();
    private readonly ConcurrentDictionary<string, bool> _refreshTokens = new();
    private int _issued;
    private int _refreshCount;

    public FakeOAuthServer()
    {
        Port = LoopbackRedirect.FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _serving = Task.Run(ServeAsync);
        Browser = new FollowingBrowser(this);
    }

    public int Port { get; }

    public string McpUrl => $"http://127.0.0.1:{Port}/mcp";

    public string Issuer => $"http://127.0.0.1:{Port}/auth";

    /// <summary>The lifetime of the access tokens it gives out, in seconds.</summary>
    public int ExpiresIn { get; set; } = 3600;

    /// <summary>When set, authorize sends <c>error=access_denied</c> back, as when the person refuses.</summary>
    public bool Deny { get; set; }

    /// <summary>The <c>authorization_endpoint</c> it names, when not its own (a link kc must not open).</summary>
    public string? AuthorizationEndpoint { get; set; }

    /// <summary>When set, its metadata is only at <c>/.well-known/openid-configuration</c>, as with an OpenID Connect provider.</summary>
    public bool OpenIdConfigurationOnly { get; set; }

    public FollowingBrowser Browser { get; }

    public ConcurrentQueue<string> RegisteredRedirects { get; } = new();

    public int Refreshes => _refreshCount;

    public ConcurrentQueue<(string Token, string Hint, string? ClientId)> Revoked { get; } = new();

    /// <summary>Every token value it gave out, to check none of them leaks.</summary>
    public ConcurrentQueue<string> Issued { get; } = new();

    public string? LastAccessToken { get; private set; }

    /// <summary>Refuses every access token given out so far; the refresh tokens still work.</summary>
    public void ExpireAccessTokens() => _accessTokens.Clear();

    /// <summary>Forgets every token, so only a new sign-in gets through.</summary>
    public void ForgetTokens()
    {
        _accessTokens.Clear();
        _refreshTokens.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Close();
        await _serving;
        _stop.Dispose();
    }

    private static async Task<System.Collections.Specialized.NameValueCollection> FormAsync(HttpListenerRequest request) =>
        HttpUtility.ParseQueryString(await new StreamReader(request.InputStream).ReadToEndAsync());

    private static async Task JsonAsync(HttpListenerContext context, int status, JsonNode body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var request = context.Request;
        string path = request.Url!.AbsolutePath;
        try
        {
            switch (request.HttpMethod, path)
            {
                case ("GET", "/.well-known/oauth-protected-resource/mcp"):
                    await JsonAsync(context, 200, new JsonObject { ["resource"] = McpUrl, ["authorization_servers"] = new JsonArray(Issuer) });
                    break;
                case ("GET", "/.well-known/oauth-authorization-server/auth") when !OpenIdConfigurationOnly:
                case ("GET", "/.well-known/openid-configuration/auth") when OpenIdConfigurationOnly:
                    await JsonAsync(context, 200, Metadata());
                    break;
                case ("POST", "/auth/register"):
                    await RegisterAsync(context);
                    break;
                case ("GET", "/auth/authorize"):
                    Authorize(context);
                    break;
                case ("POST", "/auth/token"):
                    await TokenAsync(context);
                    break;
                case ("POST", "/auth/revoke"):
                    var form = await FormAsync(request);
                    Revoked.Enqueue((form["token"]!, form["token_type_hint"]!, form["client_id"]));
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                    break;
                case ("POST", "/mcp"):
                    await McpAsync(context);
                    break;
                default:
                    context.Response.StatusCode = 405;
                    context.Response.Close();
                    break;
            }
        }
        catch (HttpListenerException)
        {
            // The client went away.
        }
    }

    private JsonObject Metadata() => new()
    {
        ["issuer"] = Issuer,
        ["authorization_endpoint"] = AuthorizationEndpoint ?? $"{Issuer}/authorize",
        ["token_endpoint"] = $"{Issuer}/token",
        ["registration_endpoint"] = $"{Issuer}/register",
        ["revocation_endpoint"] = $"{Issuer}/revoke",
        ["response_types_supported"] = new JsonArray("code"),
        ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
        ["code_challenge_methods_supported"] = new JsonArray("S256"),
        ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
        ["authorization_response_iss_parameter_supported"] = true,
    };

    private async Task RegisterAsync(HttpListenerContext context)
    {
        var body = JsonNode.Parse(await new StreamReader(context.Request.InputStream).ReadToEndAsync())!;
        RegisteredRedirects.Enqueue((string)body["redirect_uris"]![0]!);
        await JsonAsync(context, 201, new JsonObject
        {
            ["client_id"] = $"client-{RegisteredRedirects.Count}",
            ["redirect_uris"] = body["redirect_uris"]!.DeepClone(),
            ["token_endpoint_auth_method"] = "none",
        });
    }

    private void Authorize(HttpListenerContext context)
    {
        var query = context.Request.QueryString;
        string redirect = query["redirect_uri"]!;
        string state = Uri.EscapeDataString(query["state"]!);
        string iss = Uri.EscapeDataString(Issuer);
        string answer;
        if (Deny)
        {
            answer = $"{redirect}?error=access_denied&state={state}&iss={iss}";
        }
        else
        {
            string code = Guid.NewGuid().ToString("N");
            _codes[code] = redirect;
            answer = $"{redirect}?code={code}&state={state}&iss={iss}";
        }

        context.Response.StatusCode = 302;
        context.Response.RedirectLocation = answer;
        context.Response.Close();
    }

    private async Task TokenAsync(HttpListenerContext context)
    {
        var form = await FormAsync(context.Request);
        bool valid = form["grant_type"] switch
        {
            "authorization_code" => _codes.TryRemove(form["code"] ?? string.Empty, out _),
            "refresh_token" => _refreshTokens.TryRemove(form["refresh_token"] ?? string.Empty, out _),
            _ => false,
        };
        if (!valid)
        {
            await JsonAsync(context, 400, new JsonObject { ["error"] = "invalid_grant" });
            return;
        }

        if (form["grant_type"] == "refresh_token")
        {
            Interlocked.Increment(ref _refreshCount);
        }

        int n = Interlocked.Increment(ref _issued);
        string access = $"access-{n}-{Guid.NewGuid():N}";
        string refresh = $"refresh-{n}-{Guid.NewGuid():N}";
        _accessTokens[access] = true;
        _refreshTokens[refresh] = true;
        Issued.Enqueue(access);
        Issued.Enqueue(refresh);
        LastAccessToken = access;
        await JsonAsync(context, 200, new JsonObject
        {
            ["access_token"] = access,
            ["refresh_token"] = refresh,
            ["token_type"] = "Bearer",
            ["expires_in"] = ExpiresIn,
        });
    }

    private async Task McpAsync(HttpListenerContext context)
    {
        string? bearer = context.Request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
        if (bearer is null || !_accessTokens.ContainsKey(bearer))
        {
            context.Response.StatusCode = 401;
            context.Response.AddHeader("WWW-Authenticate", $"Bearer realm=\"OAuth\", error=\"invalid_token\", resource_metadata=\"http://127.0.0.1:{Port}/.well-known/oauth-protected-resource/mcp\"");
            context.Response.Close();
            return;
        }

        var message = JsonNode.Parse(await new StreamReader(context.Request.InputStream).ReadToEndAsync())!;
        if (message["id"] is not { } id)
        {
            context.Response.StatusCode = 202;
            context.Response.Close();
            return;
        }

        JsonNode? result = (string?)message["method"] switch
        {
            "initialize" => new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = new JsonObject { ["name"] = "secure", ["version"] = "1" } },
            "tools/list" => new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "ping", ["description"] = "Pings.", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
            "tools/call" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "pong" }) },
            _ => null,
        };
        var reply = result is null
            ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" } }
            : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
        await JsonAsync(context, 200, reply);
    }

    /// <summary>The test's browser: opening a sign-in visits the authorization URL and follows its redirect to kc, as a person who signs in would.</summary>
    internal sealed class FollowingBrowser(FakeOAuthServer owner) : IMcpSignIn
    {
        private int _opened;

        public int Opened => _opened;

        /// <summary>When set, the browser opens but nobody signs in.</summary>
        public bool Idle { get; set; }

        public ValueTask<bool> OpenBrowserAsync(string server, Uri authorizationUri, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _opened);
            if (!Idle)
            {
                // A browser opens beside kc: the redirect arrives while kc waits for it.
                _ = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    using var response = await http.GetAsync(authorizationUri, owner._stop.Token);
                });
            }

            return ValueTask.FromResult(true);
        }
    }
}
