// The roots API is deprecated in the newest MCP spec; KitsuneCode still supports it for servers that use it.
#pragma warning disable MCP9005
using System.IO.Pipelines;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KitsuneCode.Tests.Mcp;

/// <summary>An in-process MCP server that asks the client for its roots, connected through pipes.</summary>
public class McpRootsTests
{
    internal sealed class FakeServer : IAsyncDisposable
    {
        readonly Pipe _toServer = new(), _toClient = new();
        readonly McpServer _server;
        readonly Task _run;
        int _changes;

        public FakeServer(CancellationToken cancellationToken)
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "fake", Version = "1" },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [new Tool { Name = "roots", Description = "Lists roots.", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() }],
                    }),
                    CallToolHandler = async (request, ct) =>
                    {
                        AnnouncedListChanged = request.Server.ClientCapabilities?.Roots?.ListChanged == true;
                        var roots = await request.Server.RequestRootsAsync(new ListRootsRequestParams(), ct);
                        return new CallToolResult { Content = [new TextContentBlock { Text = string.Join("\n", roots.Roots.Select(r => r.Uri)) }] };
                    },
                },
            };
            _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
            _server.RegisterNotificationHandler(NotificationMethods.RootsListChangedNotification, (_, _) => { Interlocked.Increment(ref _changes); return ValueTask.CompletedTask; });
            _run = _server.RunAsync(cancellationToken);
        }

        public IClientTransport Transport => new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());
        public bool AnnouncedListChanged { get; private set; }
        public int Changes => Volatile.Read(ref _changes);

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            try { await _run; } catch (Exception) { /* the pipes close with the client */ }
        }
    }

    static AgentConfig Agent() =>
        JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__fake__*": "allow" } }""", ConfigLoader.JsonOptions)!;

    static ToolContext Context(TempDir dir) => new() { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" };

    static async Task<string> ListRoots(McpServers servers, TempDir dir) =>
        (await servers.Tools.Single().ExecuteAsync(default, Context(dir), CancellationToken.None)).Output;

    [Fact]
    public async Task Roots_are_announced_and_answered_with_the_working_folder_as_a_file_uri()
    {
        using var dir = new TempDir();
        string folder = Directory.CreateDirectory(dir.Combine("my project")).FullName;
        await using var fake = new FakeServer(TestContext.Current.CancellationToken);
        var config = new McpConfig { Servers = { ["fake"] = new() { Type = McpTransport.Stdio, Command = "unused" } } };
        await using var servers = new McpServers(config, folder, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt"))) { TransportFactory = _ => fake.Transport };
        var notices = new List<string>();
        await servers.EnsureConnectedAsync(Agent(), notices.Add, CancellationToken.None);

        Assert.Empty(notices);
        string root = await ListRoots(servers, dir);
        Assert.True(fake.AnnouncedListChanged);
        Assert.Equal(new Uri(folder).AbsoluteUri, root);
        Assert.StartsWith("file:///", root);
        Assert.Contains("my%20project", root);
    }

    [Fact]
    public async Task Changing_the_folder_notifies_the_server_and_the_next_list_returns_the_new_folder()
    {
        using var dir = new TempDir();
        string first = Directory.CreateDirectory(dir.Combine("one")).FullName, second = Directory.CreateDirectory(dir.Combine("two")).FullName;
        string current = first;
        await using var fake = new FakeServer(TestContext.Current.CancellationToken);
        var config = new McpConfig { Servers = { ["fake"] = new() { Type = McpTransport.Stdio, Command = "unused" } } };
        await using var servers = new McpServers(config, () => current, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt"))) { TransportFactory = _ => fake.Transport };
        await servers.EnsureConnectedAsync(Agent(), _ => { }, CancellationToken.None);
        Assert.Equal(new Uri(first).AbsoluteUri, await ListRoots(servers, dir));

        current = second;
        await servers.NotifyRootsChangedAsync();
        for (int i = 0; i < 100 && fake.Changes == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, fake.Changes);
        Assert.Equal(new Uri(second).AbsoluteUri, await ListRoots(servers, dir));
    }
}
