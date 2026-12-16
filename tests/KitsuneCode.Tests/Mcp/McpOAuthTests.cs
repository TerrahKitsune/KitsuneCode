using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Mcp;

/// <summary>
/// An http server behind the MCP authorization flow (OAuth 2.1): the sign-in in the browser, the tokens kept in <c>oauth\</c> and shared
/// by sessions, refresh, what a connect that may not open a browser does, and signing out. All against an in-process fake.
/// </summary>
public class McpOAuthTests
{
    private static readonly AgentConfig Agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__secure__*": "allow" } }""", ConfigLoader.JsonOptions)!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_first_sign_in_opens_the_browser_and_keeps_the_tokens_in_the_oauth_folder()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);

        var status = await servers.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        Assert.Equal(McpServerState.Connected, status.State);
        Assert.Equal(1, status.ToolCount);
        Assert.Equal(1, fake.Browser.Opened);
        var saved = JsonDocument.Parse(File.ReadAllText(OAuthFile(dir))).RootElement;
        Assert.Equal(fake.McpUrl, saved.GetProperty("url").GetString());
        int port = saved.GetProperty("redirectPort").GetInt32();
        Assert.Equal($"http://127.0.0.1:{port}/callback", Assert.Single(fake.RegisteredRedirects));
        Assert.Equal(fake.LastAccessToken, saved.GetProperty("tokens").GetProperty("accessToken").GetString());
        Assert.Equal("client-1", saved.GetProperty("tokens").GetProperty("clientId").GetString());
    }

    [Fact]
    public async Task A_later_session_reuses_the_saved_sign_in_without_a_browser()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using (var first = Servers(dir, fake.McpUrl, fake.Browser))
        {
            await first.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        }

        await using var later = Servers(dir, fake.McpUrl, signIn: null);
        var status = await later.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        Assert.Equal(McpServerState.Connected, status.State);
        Assert.Equal(1, fake.Browser.Opened);
        Assert.Single(fake.RegisteredRedirects);
    }

    [Fact]
    public async Task An_expired_token_is_refreshed_without_a_browser()
    {
        await using var fake = new FakeOAuthServer { ExpiresIn = 1 };
        using var dir = new TempDir();
        await using (var first = Servers(dir, fake.McpUrl, fake.Browser))
        {
            await first.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        }

        string firstToken = fake.LastAccessToken!;
        await Task.Delay(1200, Ct);
        await using var later = Servers(dir, fake.McpUrl, signIn: null);
        var status = await later.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        Assert.Equal(McpServerState.Connected, status.State);
        Assert.Equal(1, fake.Refreshes);
        Assert.Equal(1, fake.Browser.Opened);
        Assert.NotEqual(firstToken, fake.LastAccessToken);
        Assert.Contains(fake.LastAccessToken!, File.ReadAllText(OAuthFile(dir)));
    }

    [Fact]
    public async Task A_server_whose_url_changed_does_not_get_the_old_token_and_asks_again()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using (var first = Servers(dir, fake.McpUrl, fake.Browser))
        {
            await first.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        }

        await using var moved = Servers(dir, fake.McpUrl + "?v=2", fake.Browser);
        var status = await moved.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        Assert.Equal(McpServerState.Connected, status.State);
        Assert.Equal(2, fake.Browser.Opened);
        Assert.Contains("?v=2", File.ReadAllText(OAuthFile(dir)));
    }

    [Fact]
    public async Task A_connect_before_a_turn_never_opens_the_browser_and_leaves_a_notice()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        var notices = new List<string>();

        await servers.EnsureConnectedAsync(Agent, notices.Add, Ct);

        Assert.Equal("secure needs a sign-in: connect it in /mcp", Assert.Single(notices));
        Assert.Equal(McpServerState.NeedsSignIn, Assert.Single(servers.Status()).State);
        Assert.Equal(0, fake.Browser.Opened);
        Assert.False(File.Exists(OAuthFile(dir)));
    }

    [Fact]
    public async Task A_headless_connect_before_a_turn_says_the_sign_in_can_only_be_done_in_a_window()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, signIn: null);
        var notices = new List<string>();

        await servers.EnsureConnectedAsync(Agent, notices.Add, Ct);

        Assert.Equal("secure needs a sign-in, which can only be done in a kc window (c on secure in /mcp)", Assert.Single(notices));
        Assert.Equal(McpServerState.NeedsSignIn, Assert.Single(servers.Status()).State);
    }

    [Fact]
    public async Task Without_a_sign_in_seam_a_call_is_told_to_sign_in_in_the_window()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        CacheTheTools(dir);
        await using var servers = Servers(dir, fake.McpUrl, signIn: null);

        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.True(result.IsError);
        Assert.Equal("mcp__secure__ping could not run: secure needs the user to sign in, which can only be done in the window (/mcp).", result.Output);
        Assert.Equal(McpServerState.NeedsSignIn, Assert.Single(servers.Status()).State);
    }

    [Fact]
    public async Task A_call_in_the_window_signs_in_and_runs()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        CacheTheTools(dir);
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);

        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.False(result.IsError, result.Output);
        Assert.Equal("pong", result.Output);
        Assert.Equal(1, fake.Browser.Opened);
    }

    [Fact]
    public async Task A_token_refused_during_a_call_signs_in_again_and_sends_the_call_once_more()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        await servers.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        fake.ForgetTokens();
        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.False(result.IsError, result.Output);
        Assert.EndsWith("pong", result.Output);
        Assert.Equal(2, fake.Browser.Opened);
    }

    [Fact]
    public async Task A_refused_sign_in_tells_the_call_it_was_not_finished()
    {
        await using var fake = new FakeOAuthServer { Deny = true };
        using var dir = new TempDir();
        CacheTheTools(dir);
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);

        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.Equal("mcp__secure__ping could not run: the user did not finish signing in to secure.", result.Output);
        Assert.Equal(McpServerState.NeedsSignIn, Assert.Single(servers.Status()).State);
    }

    [Fact]
    public async Task A_sign_in_that_takes_too_long_tells_the_call_it_was_not_finished()
    {
        await using var fake = new FakeOAuthServer();
        fake.Browser.Idle = true;
        using var dir = new TempDir();
        CacheTheTools(dir);
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        servers.SignInLimit = TimeSpan.FromSeconds(1);

        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.Equal("mcp__secure__ping could not run: the user did not finish signing in to secure.", result.Output);
        Assert.Equal(1, fake.Browser.Opened);
    }

    [Fact]
    public async Task A_sign_in_link_that_is_not_https_is_never_opened_and_the_sign_in_is_not_finished()
    {
        await using var fake = new FakeOAuthServer { AuthorizationEndpoint = "http://auth.example/authorize" };
        using var dir = new TempDir();
        CacheTheTools(dir);
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);

        var result = await Assert.Single(servers.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.Equal("mcp__secure__ping could not run: the user did not finish signing in to secure.", result.Output);
        Assert.Equal(0, fake.Browser.Opened);
        Assert.Contains("the sign-in link is not https, so it was not opened (http://auth.example)", File.ReadAllText(dir.Combine("log.txt")));
    }

    [Theory]
    [InlineData("https://auth.example/authorize?state=s", true)]
    [InlineData("http://127.0.0.1:8080/authorize", true)]
    [InlineData("http://localhost/authorize", true)]
    [InlineData("http://[::1]/authorize", true)]
    [InlineData("http://auth.example/authorize", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Only_an_https_link_or_one_to_this_machine_may_be_opened(string link, bool mayOpen)
    {
        Assert.Equal(mayOpen, McpSignInFlow.MayOpen(new Uri(link)));
    }

    [Fact]
    public async Task A_busy_redirect_port_registers_the_client_again_with_a_new_one()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using (var first = Servers(dir, fake.McpUrl, fake.Browser))
        {
            await first.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        }

        int oldPort = RedirectPort(dir);
        var squatter = new TcpListener(IPAddress.Loopback, oldPort);
        squatter.Start();
        try
        {
            fake.ForgetTokens();
            await using var later = Servers(dir, fake.McpUrl, fake.Browser);
            var status = await later.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

            Assert.Equal(McpServerState.Connected, status.State);
            Assert.NotEqual(oldPort, RedirectPort(dir));
            Assert.Equal(2, fake.RegisteredRedirects.Count);
            Assert.Equal($"http://127.0.0.1:{RedirectPort(dir)}/callback", fake.RegisteredRedirects.Last());
        }
        finally
        {
            squatter.Stop();
        }
    }

    [Fact]
    public async Task Two_sessions_sharing_the_folder_use_the_newest_token()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var one = Servers(dir, fake.McpUrl, fake.Browser);
        await one.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        await using var two = Servers(dir, fake.McpUrl, signIn: null);
        await two.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        fake.ExpireAccessTokens();
        var first = await Assert.Single(one.Tools).ExecuteAsync(default, Context(dir), Ct);
        var second = await Assert.Single(two.Tools).ExecuteAsync(default, Context(dir), Ct);

        Assert.Equal("pong", first.Output);
        Assert.Equal("pong", second.Output);
        Assert.Equal(1, fake.Refreshes);
        Assert.Equal(1, fake.Browser.Opened);
        Assert.Contains(fake.LastAccessToken!, File.ReadAllText(OAuthFile(dir)));
    }

    [Fact]
    public async Task Signing_out_deletes_the_file_revokes_the_tokens_and_disconnects()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        await servers.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        string access = fake.LastAccessToken!;

        await servers.SignOutAsync("secure", Ct);

        Assert.False(File.Exists(OAuthFile(dir)));
        Assert.Equal(McpServerState.Disconnected, Assert.Single(servers.Status()).State);
        var revoked = fake.Revoked.ToList();
        Assert.Equal(["refresh_token", "access_token"], revoked.Select(r => r.Hint));
        Assert.Equal(access, revoked[1].Token);
        Assert.All(revoked, r => Assert.Equal("client-1", r.ClientId));
    }

    [Fact]
    public async Task Signing_out_finds_the_revocation_endpoint_in_the_openid_configuration_too()
    {
        await using var fake = new FakeOAuthServer { OpenIdConfigurationOnly = true };
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        await servers.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        await servers.SignOutAsync("secure", Ct);

        Assert.Equal(["refresh_token", "access_token"], fake.Revoked.Select(r => r.Hint));
    }

    [Fact]
    public async Task No_token_reaches_the_log()
    {
        await using var fake = new FakeOAuthServer { ExpiresIn = 1 };
        using var dir = new TempDir();
        await using (var first = Servers(dir, fake.McpUrl, fake.Browser))
        {
            await first.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        }

        await Task.Delay(1200, Ct);
        await using var later = Servers(dir, fake.McpUrl, fake.Browser);
        await later.ReconnectAsync("secure", Agent, Ct, maySignIn: true);
        await later.SignOutAsync("secure", Ct);

        string log = File.ReadAllText(dir.Combine("log.txt"));
        Assert.Contains("signed out", log);
        Assert.NotEmpty(fake.Issued);
        Assert.All(fake.Issued, token => Assert.DoesNotContain(token, log));
    }

    [Fact]
    public async Task The_oauth_file_is_readable_by_the_current_user_only()
    {
        await using var fake = new FakeOAuthServer();
        using var dir = new TempDir();
        await using var servers = Servers(dir, fake.McpUrl, fake.Browser);
        await servers.ReconnectAsync("secure", Agent, Ct, maySignIn: true);

        string path = OAuthFile(dir);
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(path).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var owner = WindowsIdentity.GetCurrent().User;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                Assert.Equal(owner, rule.IdentityReference);
            }
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    private static McpServers Servers(TempDir dir, string url, IMcpSignIn? signIn)
    {
        var config = new McpConfig { Servers = { ["secure"] = new() { Type = McpTransport.Http, Url = url, TimeoutMs = 10000 } } };
        return new McpServers(config, () => dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")), cacheDir: dir.Combine("cache"), oauthDir: dir.Combine("oauth"), signIn: signIn);
    }

    private static string OAuthFile(TempDir dir) => dir.Combine("oauth", "secure.json");

    private static int RedirectPort(TempDir dir) => JsonDocument.Parse(File.ReadAllText(OAuthFile(dir))).RootElement.GetProperty("redirectPort").GetInt32();

    /// <summary>The tools a server reported before, so they are offered and a call can start it.</summary>
    private static void CacheTheTools(TempDir dir)
    {
        var schema = JsonDocument.Parse("""{"type":"object"}""").RootElement;
        new McpToolCache(dir.Combine("cache"), new FileLog(dir.Combine("log.txt"))).Write("secure", [new McpReportedTool("ping", "Pings.", schema)]);
    }

    private static ToolContext Context(TempDir dir) => new() { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" };
}
