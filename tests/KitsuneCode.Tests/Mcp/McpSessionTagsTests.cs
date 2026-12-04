using System.IO.Pipelines;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KitsuneCode.Tests.Mcp;

/// <summary>{kc:folder} and {kc:scratchpad} in a stdio server's args and env, and the reconnect after the working folder changes.</summary>
public class McpSessionTagsTests
{
    [Fact]
    public void The_tags_are_filled_in_with_the_folder_and_the_scratchpad()
    {
        string expanded = McpTransports.ExpandSessionTags("--root={kc:folder} --root={kc:scratchpad}", @"C:\work\site", @"C:\kc\logs\s1\scratch");

        Assert.Equal(@"--root=C:\work\site --root=C:\kc\logs\s1\scratch", expanded);
    }

    [Fact]
    public void A_scratchpad_tag_without_a_scratchpad_is_an_error()
    {
        var error = Assert.Throws<InvalidOperationException>(() => McpTransports.ExpandSessionTags("--root={kc:scratchpad}", @"C:\work", null));

        Assert.Contains("{kc:scratchpad}", error.Message);
    }

    [Fact]
    public async Task A_folder_change_reconnects_only_the_connected_servers_that_use_the_folder_tag()
    {
        using var dir = new TempDir();
        var config = new McpConfig
        {
            Servers =
            {
                ["tagged"] = new() { Type = McpTransport.Stdio, Command = "unused", Args = ["--root={kc:folder}"] },
                ["plain"] = new() { Type = McpTransport.Stdio, Command = "unused" },
            },
        };
        var fakes = new List<FakeServer>();
        var starts = new Dictionary<string, int>();
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")))
        {
            TransportFactory = name =>
            {
                starts[name] = starts.GetValueOrDefault(name) + 1;
                var fake = new FakeServer(TestContext.Current.CancellationToken);
                fakes.Add(fake);
                return fake.Transport;
            },
        };
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__tagged__*": "allow", "mcp__plain__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await servers.EnsureConnectedAsync(agent, _ => { }, TestContext.Current.CancellationToken);

        await servers.FolderChangedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, starts["tagged"]);
        Assert.Equal(1, starts["plain"]);
        Assert.All(servers.Status(), s => Assert.Equal(McpServerState.Connected, s.State));
        foreach (var fake in fakes)
        {
            await fake.DisposeAsync();
        }
    }

    /// <summary>An in-process MCP server with one tool, connected through pipes.</summary>
    internal sealed class FakeServer : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private readonly McpServer _server;
        private readonly Task _run;

        public FakeServer(CancellationToken cancellationToken)
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "fake", Version = "1" },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [new Tool { Name = "echo", Description = "Answers ok.", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() }],
                    }),
                    CallToolHandler = (_, _) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] }),
                },
            };
            _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
            _run = _server.RunAsync(cancellationToken);
        }

        public IClientTransport Transport => new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            try
            {
                await _run;
            }
            catch (Exception)
            {
                // The pipes close with the client.
            }
        }
    }
}
