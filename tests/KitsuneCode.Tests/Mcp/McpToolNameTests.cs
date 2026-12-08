using System.IO.Pipelines;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KitsuneCode.Tests.Mcp;

/// <summary>The names MCP tools are offered under: what a model API takes, and one tool to a name.</summary>
public class McpToolNameTests
{
    [Fact]
    public async Task A_name_a_model_api_would_refuse_is_made_of_letters_digits_underscores_and_dashes_and_still_reaches_the_tool()
    {
        var (servers, fakes, dir) = await ConnectAsync(new() { ["my.srv"] = ["fs/read", "plain-tool"] }, """{ "mcp__my_srv__*": "allow" }""");
        using (dir)
        {
            await using (servers)
            {
                var names = servers.Tools.Select(t => t.Name).Order().ToList();
                Assert.Equal(["mcp__my_srv__fs_read", "mcp__my_srv__plain-tool"], names);
                Assert.All(names, n => Assert.Matches("^[A-Za-z0-9_-]{1,64}$", n));
                var result = await servers.Tools.Single(t => t.Name == "mcp__my_srv__fs_read")
                    .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), new Core.Tools.ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" }, CancellationToken.None);
                Assert.Equal("called fs/read", result.Output);
            }
            foreach (var fake in fakes)
            {
                await fake.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Two_tools_that_would_get_the_same_name_get_different_ones()
    {
        var (servers, fakes, dir) = await ConnectAsync(new() { ["a__b"] = ["c"], ["a"] = ["b__c"] }, """{ "mcp__*": "allow" }""");
        using (dir)
        {
            await using (servers)
            {
                var names = servers.Tools.Select(t => t.Name).ToList();
                Assert.Equal(2, names.Distinct().Count());
                Assert.All(names, n => Assert.StartsWith("mcp__a__b__c", n));
            }
            foreach (var fake in fakes)
            {
                await fake.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_tool_that_already_starts_with_the_servers_name_does_not_get_it_twice()
    {
        var (servers, fakes, dir) = await ConnectAsync(new() { ["mint"] = ["mint_bash", "mint__file_read", "mint_", "other"] }, """{ "mcp__mint__*": "allow" }""");
        using (dir)
        {
            await using (servers)
            {
                var names = servers.Tools.Select(t => t.Name).Order().ToList();
                Assert.Equal(["mcp__mint__bash", "mcp__mint__file_read", "mcp__mint__mint_", "mcp__mint__other"], names);
            }

            foreach (var fake in fakes)
            {
                await fake.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_long_name_is_cut_to_what_a_model_api_takes()
    {
        var (servers, fakes, dir) = await ConnectAsync(new() { ["srv"] = [new string('x', 100)] }, """{ "mcp__srv__*": "allow" }""");
        using (dir)
        {
            await using (servers)
            {
                Assert.Equal(64, servers.Tools.Single().Name.Length);
            }

            foreach (var fake in fakes)
            {
                await fake.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_stdio_env_value_with_a_reference_inside_it_is_filled_in_and_an_unset_one_is_an_error_naming_the_variable()
    {
        using var dir = new TempDir();
        var config = new McpConfig();
        config.Servers["s"] = new McpServerConfig { Type = McpTransport.Stdio, Command = "dotnet", TimeoutMs = 5000, Env = { ["TOKEN"] = "Bearer {env:KC_TEST_UNSET_VARIABLE_FOR_MCP_ENV}" } };
        await using var mcp = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__s__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        var notices = new List<string>();

        await mcp.EnsureConnectedAsync(agent, notices.Add, CancellationToken.None);

        Assert.Contains("KC_TEST_UNSET_VARIABLE_FOR_MCP_ENV", Assert.Single(notices));
    }

    private static async Task<(McpServers Servers, List<ListingServer> Fakes, TempDir Dir)> ConnectAsync(Dictionary<string, string[]> servers, string tools)
    {
        var dir = new TempDir();
        var fakes = new List<ListingServer>();
        var config = new McpConfig();
        foreach (var name in servers.Keys)
        {
            config.Servers[name] = new McpServerConfig { Type = McpTransport.Stdio, Command = "unused", TimeoutMs = 10000 };
        }

        var mcp = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")))
        {
            TransportFactory = name =>
            {
                var fake = new ListingServer(servers[name]);
                fakes.Add(fake);
                return fake.Start();
            },
        };
        var agent = JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "a", "tools": {{tools}} }""", ConfigLoader.JsonOptions)!;
        await mcp.EnsureConnectedAsync(agent, _ => { }, CancellationToken.None);
        return (mcp, fakes, dir);
    }

    /// <summary>An in-process MCP server that lists tools of the given names.</summary>
    private sealed class ListingServer(params string[] tools) : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private McpServer? _server;
        private Task _run = Task.CompletedTask;

        public IClientTransport Start()
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "fake", Version = "1" },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [.. tools.Select(t => new Tool { Name = t, Description = t, InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() })],
                    }),
                    CallToolHandler = (request, _) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "called " + request.Params!.Name }] }),
                },
            };
            _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
            _run = _server.RunAsync(CancellationToken.None);
            return new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());
        }

        public async ValueTask DisposeAsync()
        {
            if (_server is not null)
            {
                await _server.DisposeAsync();
            }

            await _toClient.Writer.CompleteAsync();
            await _toServer.Reader.CompleteAsync();
            try
            {
                await _run;
            }
            catch (Exception) { }
        }
    }
}
