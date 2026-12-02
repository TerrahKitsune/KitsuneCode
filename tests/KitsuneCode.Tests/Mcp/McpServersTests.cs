using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Tests.Mcp;

/// <summary>Against real Kitsune MCP servers; skipped where Kitsune isn't installed.</summary>
public class McpServersTests
{
    // Where Kitsune and its MCP scripts are: KC_TEST_KITSUNE_EXE and KC_TEST_KITSUNE_LUA name them; without them these tests are skipped.
    private static readonly string Kitsune = Environment.GetEnvironmentVariable("KC_TEST_KITSUNE_EXE") ?? string.Empty;
    private static readonly string KitsuneLua = Environment.GetEnvironmentVariable("KC_TEST_KITSUNE_LUA") ?? string.Empty;

    [Fact]
    public async Task Stdio_server_tools_are_named_and_called()
    {
        RequireKitsune();
        using var dir = new TempDir();
        var config = new McpConfig { Servers = { ["kitsune-lua"] = new() { Type = McpTransport.Stdio, Command = Kitsune, Args = [KitsuneLua] }, ["unused"] = new() { Type = McpTransport.Stdio, Command = "nope.exe" } } };
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var notices = new List<string>();
        await servers.EnsureConnectedAsync(Agent("""{ "mcp__kitsune-lua__run_lua": "allow" }"""), notices.Add, CancellationToken.None);

        Assert.Empty(notices);
        var status = servers.Status().ToDictionary(s => s.Name);
        Assert.Equal(McpServerState.Connected, status["kitsune-lua"].State);
        Assert.Equal(McpServerState.NotStarted, status["unused"].State);
        var run = servers.Tools.Single(t => t.Name == "mcp__kitsune-lua__run_lua");
        var result = await run.ExecuteAsync(JsonSerializer.SerializeToElement(new { code = "return 6*7" }), Context(dir), CancellationToken.None);
        Assert.Equal("42", result.Output);
        var failed = await run.ExecuteAsync(JsonSerializer.SerializeToElement(new { code = "error('bad')" }), Context(dir), CancellationToken.None);
        Assert.True(failed.IsError);
    }

    [Fact]
    public async Task A_server_that_fails_to_start_is_reported_not_thrown()
    {
        using var dir = new TempDir();
        var config = new McpConfig { Servers = { ["broken"] = new() { Type = McpTransport.Stdio, Command = dir.Combine("missing.exe"), TimeoutMs = 5000 } } };
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var notices = new List<string>();
        await servers.EnsureConnectedAsync(Agent("""{ "mcp__broken__*": "allow" }"""), notices.Add, CancellationToken.None);
        Assert.Equal(McpServerState.Failed, servers.Status().Single().State);
        Assert.StartsWith("MCP server broken failed to start", Assert.Single(notices));
    }

    [Fact]
    public async Task Cancelling_a_connect_leaves_the_server_to_be_tried_again()
    {
        using var dir = new TempDir();
        string bash = Core.Setup.ShellDetector.Detect().Path!;
        string script = dir.File("mute.sh", "sleep 305\n").Replace('\\', '/');
        var config = new McpConfig { Servers = { ["mute"] = new() { Type = McpTransport.Stdio, Command = bash, Args = [script], TimeoutMs = 60000 } } };
        await using (var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt"))))
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var notices = new List<string>();
            try
            {
                await servers.EnsureConnectedAsync(Agent("""{ "mcp__mute__*": "allow" }"""), notices.Add, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                notices.Add("cancelled");
            }
            Assert.Equal(["cancelled"], notices);
            var status = servers.Status().Single();
            Assert.Equal(McpServerState.NotStarted, status.State);
        }

        // The transport ends the server process only; its own child is left to the session job, so end it here.
        foreach (var p in Process.GetProcessesByName("sleep").Where(p => Tools.BashToolTests.CommandLine(p.Id)?.EndsWith(" 305") == true))
        {
            p.Kill();
        }
    }

    [Fact]
    public async Task Http_server_answering_plain_json_works()
    {
        RequireKitsune();
        using var dir = new TempDir();
        int port = FreePort();
        using var server = Process.Start(new ProcessStartInfo(Kitsune, [KitsuneLua, "--http", $"127.0.0.1:{port}"]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            var config = new McpConfig { Servers = { ["kl"] = new() { Type = McpTransport.Http, Url = $"http://127.0.0.1:{port}/mcp" } } };
            await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
            await servers.EnsureConnectedAsync(Agent("""{ "mcp__kl__*": "allow" }"""), _ => { }, CancellationToken.None);
            var run = servers.Tools.Single(t => t.Name == "mcp__kl__run_lua");
            Assert.Equal("7", (await run.ExecuteAsync(JsonSerializer.SerializeToElement(new { code = "return 3+4" }), Context(dir), CancellationToken.None)).Output);
        }
        finally
        {
            server.Kill(true);
        }
    }

    [Theory]
    [InlineData("decline", "\"default:decline\"")]
    [InlineData("cancel", "\"default:cancel\"")]
    public async Task Headless_elicitation_is_answered_at_once(string action, string expected)
    {
        RequireKitsune();
        using var dir = new TempDir();
        string script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mcp", "elicit.lua");
        var config = new McpConfig { Servers = { ["form"] = new() { Type = McpTransport.Stdio, Command = Kitsune, Args = [script] } } };
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer(action), new FileLog(dir.Combine("log.txt")));
        await servers.EnsureConnectedAsync(Agent("""{ "mcp__form__ask": "allow" }"""), _ => { }, CancellationToken.None);
        var ask = servers.Tools.Single();
        Assert.Equal(expected, (await ask.ExecuteAsync(default, Context(dir), CancellationToken.None)).Output);
    }

    [Fact]
    public async Task An_elicitation_handler_can_submit_answers()
    {
        RequireKitsune();
        using var dir = new TempDir();
        string script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mcp", "elicit.lua");
        var config = new McpConfig { Servers = { ["form"] = new() { Type = McpTransport.Stdio, Command = Kitsune, Args = [script] } } };
        var handler = new Submitting();
        await using var servers = new McpServers(config, dir.Path, handler, new FileLog(dir.Combine("log.txt")));
        await servers.EnsureConnectedAsync(Agent("""{ "mcp__form__*": "allow" }"""), _ => { }, CancellationToken.None);
        var output = (await servers.Tools.Single().ExecuteAsync(default, Context(dir), CancellationToken.None)).Output;
        Assert.Equal("blue", JsonDocument.Parse(output).RootElement.GetProperty("colour").EnumerateObject().Single().Name);
        Assert.Equal(("form", "Pick a colour"), (handler.Server, handler.Message));
    }

    private static void RequireKitsune()
    {
        if (!File.Exists(Kitsune) || !File.Exists(KitsuneLua))
        {
            Assert.Skip("Set KC_TEST_KITSUNE_EXE and KC_TEST_KITSUNE_LUA to run these tests against a real Kitsune.");
        }
    }

    private static AgentConfig Agent(string tools) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "a", "tools": {{tools}} }""", ConfigLoader.JsonOptions)!;

    private static ToolContext Context(TempDir dir) => new() { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" };

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class Submitting : IElicitationHandler
    {
        public string? Server;
        public string? Message;

        public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            (Server, Message) = (server, request.Message);
            return ValueTask.FromResult(new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["colour"] = JsonSerializer.SerializeToElement("blue") } });
        }
    }
}
