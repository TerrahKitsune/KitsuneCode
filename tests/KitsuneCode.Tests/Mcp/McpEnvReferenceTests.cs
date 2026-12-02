using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Mcp;

/// <summary>{env:} references in mcp.json.</summary>
public class McpEnvReferenceTests
{
    [Fact]
    public async Task A_server_with_an_unset_variable_is_not_started_and_the_failure_names_the_variable()
    {
        using var dir = new TempDir();
        var config = new McpConfig { Servers = { ["game"] = new() { Type = McpTransport.Http, Url = "http://127.0.0.1:{env:KC_T_MISSING_PORT}/mcp", TimeoutMs = 5000 } } };
        var validated = JsonSerializer.Serialize(config, ConfigLoader.JsonOptions);
        Assert.Contains("{env:KC_T_MISSING_PORT}", validated);
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var notices = new List<string>();
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__game__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await servers.EnsureConnectedAsync(agent, notices.Add, CancellationToken.None);
        var status = servers.Status().Single();
        Assert.Equal(McpServerState.Failed, status.State);
        Assert.Contains("KC_T_MISSING_PORT", status.Error);
        Assert.Contains("KC_T_MISSING_PORT", Assert.Single(notices));
    }

    [Fact]
    public async Task Header_values_fill_in_references_anywhere_in_the_text_with_defaults_and_files()
    {
        using var dir = new TempDir();
        string tokenFile = dir.File("token.txt", "tok123\n");
        Environment.SetEnvironmentVariable("KC_T_HEADER_USER", "u");
        Environment.SetEnvironmentVariable("KC_T_HEADER_PASS", "p");
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var http = new System.Net.HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
        http.Start();
        var seen = new TaskCompletionSource<System.Collections.Specialized.NameValueCollection>();
        _ = Task.Run(
            async () =>
            {
                var context = await http.GetContextAsync();
                seen.TrySetResult(context.Request.Headers);
                context.Response.StatusCode = 500;
                context.Response.Close();
            },
            CancellationToken.None);
        try
        {
            var config = new McpConfig
            {
                Servers =
                {
                    ["game"] = new()
                {
                    Type = McpTransport.Http, Url = $"http://127.0.0.1:{port}/mcp/", TimeoutMs = 5000,
                    Headers = { ["Authorization"] = $"Bearer {{file:{tokenFile}}}", ["X-Basic"] = "{env:KC_T_HEADER_USER}:{env:KC_T_HEADER_PASS}", ["X-Fallback"] = "{env:KC_T_HEADER_UNSET:fallback}" },
                }
                },
            };
            await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
            var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__game__*": "allow" } }""", ConfigLoader.JsonOptions)!;
            await servers.EnsureConnectedAsync(agent, _ => { }, CancellationToken.None);

            var headers = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("Bearer tok123", headers["Authorization"]);
            Assert.Equal("u:p", headers["X-Basic"]);
            Assert.Equal("fallback", headers["X-Fallback"]);
        }
        finally
        {
            http.Close();
            Environment.SetEnvironmentVariable("KC_T_HEADER_USER", null);
            Environment.SetEnvironmentVariable("KC_T_HEADER_PASS", null);
        }
    }
}
