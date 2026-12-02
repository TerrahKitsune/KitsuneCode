using System.IO.Pipelines;
using System.Text.Json;
using System.Threading.Channels;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KitsuneCode.Tests.Mcp;

/// <summary>An MCP server that has gone down comes back on the next call to one of its tools, once per call, without repeating a call that may have run.</summary>
public class McpRestartTests
{
    [Fact]
    public async Task A_stdio_server_that_exited_is_started_again_for_the_next_call_and_the_result_says_so()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        Assert.Equal("ok", (await rig.CallAsync("work")).Output);

        await rig.Started[0].DisposeAsync();
        await rig.WaitUntilStoppedAsync();
        Assert.Contains("process has exited", rig.Servers.Status().Single().Error);

        var result = await rig.CallAsync("work");
        Assert.False(result.IsError, result.Output);
        Assert.StartsWith("(MCP server fake had stopped and was started again for this call.)", result.Output);
        Assert.EndsWith("ok", result.Output);
        Assert.Equal(2, rig.Started.Count);
        Assert.Equal(McpServerState.Connected, rig.Servers.Status().Single().State);
        Assert.Equal("ok", (await rig.CallAsync("work")).Output);
    }

    [Fact]
    public async Task A_call_that_ends_the_server_is_reported_and_not_run_again_and_the_next_call_restarts_it()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();

        var killed = await rig.CallAsync("die");
        Assert.True(killed.IsError);
        Assert.Contains("ended the MCP server fake", killed.Output);
        Assert.Contains("was not repeated", killed.Output);
        Assert.Equal(1, rig.Runs.Of("die"));
        Assert.Single(rig.Started);
        Assert.Equal(McpServerState.Stopped, rig.Servers.Status().Single().State);

        var next = await rig.CallAsync("work");
        Assert.StartsWith("(MCP server fake had stopped", next.Output);
        Assert.Equal(1, rig.Runs.Of("die"));
        Assert.Equal(2, rig.Started.Count);
    }

    [Fact]
    public async Task A_restart_that_fails_is_an_error_for_that_call_and_the_next_call_tries_again()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        await rig.Started[0].DisposeAsync();
        await rig.WaitUntilStoppedAsync();

        rig.FailStart = true;
        var failed = await rig.CallAsync("work");
        Assert.True(failed.IsError);
        Assert.Contains("could not be started again", failed.Output);
        Assert.Equal(McpServerState.Stopped, rig.Servers.Status().Single().State);
        Assert.Equal(2, rig.Servers.Tools.Count());

        rig.FailStart = false;
        var again = await rig.CallAsync("work");
        Assert.False(again.IsError, again.Output);
        Assert.Equal(McpServerState.Connected, rig.Servers.Status().Single().State);
    }

    [Fact]
    public async Task Calls_that_find_the_server_down_together_start_it_once()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        await rig.Started[0].DisposeAsync();
        await rig.WaitUntilStoppedAsync();

        var results = await Task.WhenAll(rig.CallAsync("work"), rig.CallAsync("work"), rig.CallAsync("work"));
        Assert.All(results, r => Assert.False(r.IsError, r.Output));
        Assert.Equal(2, rig.Started.Count);
        Assert.Equal(3, rig.Runs.Of("work"));
    }

    [Fact]
    public async Task An_http_call_refused_before_it_reached_the_server_reconnects_and_is_sent_once_more()
    {
        await using var rig = new Rig(McpTransport.Http);
        rig.Wrap = inner => new RefusesOnce(inner);
        await rig.ConnectAsync();
        Interlocked.Exchange(ref RefusesOnce.Refusals, 1);

        var result = await rig.CallAsync("work");
        Assert.False(result.IsError, result.Output);
        Assert.Contains("reconnected for this call", result.Output);
        Assert.Equal(1, rig.Runs.Of("work"));
        Assert.Equal(2, rig.Started.Count);
    }

    [Fact]
    public async Task An_http_reconnect_that_fails_is_an_error_and_makes_one_attempt_per_call()
    {
        await using var rig = new Rig(McpTransport.Http);
        rig.Wrap = inner => new RefusesOnce(inner);
        await rig.ConnectAsync();
        Interlocked.Exchange(ref RefusesOnce.Refusals, 1);
        rig.FailStart = true;

        var failed = await rig.CallAsync("work");
        Assert.True(failed.IsError);
        Assert.Contains("could not be started again", failed.Output);
        Assert.Equal(0, rig.Runs.Of("work"));
        Assert.Single(rig.Started);

        rig.FailStart = false;
        Assert.False((await rig.CallAsync("work")).IsError);
    }

    /// <summary>A server process stand-in: <c>work</c> answers, <c>die</c> ends the server in the middle of the call.</summary>
    private sealed class Fake(Counter runs, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private McpServer? _server;
        private Task _run = Task.CompletedTask;

        public IClientTransport Start(Func<ITransport, ITransport>? wrap = null)
        {
            var options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "fake", Version = "1" },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools =
                        [
                            new Tool { Name = "work", Description = "Answers.", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() },
                            new Tool { Name = "die", Description = "Ends the server.", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() },
                        ],
                    }),
                    CallToolHandler = async (request, ct) =>
                    {
                        runs.Add(request.Params!.Name);
                        if (request.Params.Name == "die")
                        {
                            _ = Task.Run(DisposeAsync, CancellationToken.None);
                            await Task.Delay(Timeout.Infinite, ct);
                        }
                        return new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] };
                    },
                },
            };
            _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
            _run = _server.RunAsync(cancellationToken);
            var client = new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());
            return wrap is null ? client : new Wrapped(client, wrap);
        }

        /// <summary>The server process ending: its end of the pipes closes.</summary>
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
            catch (Exception) { /* the pipes close with the client */ }
        }
    }

    private sealed class Wrapped(IClientTransport inner, Func<ITransport, ITransport> wrap) : IClientTransport
    {
        public string Name => inner.Name;

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) => wrap(await inner.ConnectAsync(cancellationToken));
    }

    /// <summary>Fails the next tools/call with a refused connection, as an http server that went away would.</summary>
    private sealed class RefusesOnce(ITransport inner) : ITransport
    {
        public static int Refusals;

        public string? SessionId => inner.SessionId;
        public ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            if (message is JsonRpcRequest { Method: "tools/call" } && Interlocked.CompareExchange(ref Refusals, 0, 1) == 1)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused", null, null);
            }

            return inner.SendMessageAsync(message, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Counter
    {
        private readonly List<string> _calls = [];

        public void Add(string name)
        {
            lock (_calls)
            {
                _calls.Add(name);
            }
        }

        public int Of(string name)
        {
            lock (_calls)
            {
                return _calls.Count(c => c == name);
            }
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public bool FailStart;
        public Func<ITransport, ITransport>? Wrap;
        private readonly TempDir _dir = new();
        private readonly CancellationTokenSource _stop = new();

        public Rig(McpTransport type = McpTransport.Stdio)
        {
            var server = type == McpTransport.Stdio
                ? new McpServerConfig { Type = type, Command = "unused", TimeoutMs = 10000 }
                : new McpServerConfig { Type = type, Url = "http://127.0.0.1:1/mcp", TimeoutMs = 10000 };
            var config = new McpConfig { Servers = { ["fake"] = server } };
            Servers = new McpServers(config, _dir.Path, new FixedElicitationAnswer("decline"), new FileLog(_dir.Combine("log.txt")))
            {
                TransportFactory = _ =>
                {
                    if (FailStart)
                    {
                        throw new InvalidOperationException("the server would not start");
                    }

                    var fake = new Fake(Runs, _stop.Token);
                    Started.Add(fake);
                    return fake.Start(Wrap);
                },
            };
        }

        public Counter Runs { get; } = new();
        public List<Fake> Started { get; } = [];
        public McpServers Servers { get; }

        public async Task ConnectAsync()
        {
            var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__fake__*": "allow" } }""", ConfigLoader.JsonOptions)!;
            await Servers.EnsureConnectedAsync(agent, _ => { }, CancellationToken.None);
        }

        public Task<ToolResult> CallAsync(string tool) =>
            Servers.Tools.Single(t => t.Name == "mcp__fake__" + tool)
                .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), new ToolContext { WorkingFolder = _dir.Path, SessionLogDir = _dir.Path, CallId = "c" }, CancellationToken.None);

        public async Task WaitUntilStoppedAsync()
        {
            for (int i = 0; i < 200 && Servers.Status().Single().State != McpServerState.Stopped; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(McpServerState.Stopped, Servers.Status().Single().State);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Servers.DisposeAsync();
            _dir.Dispose();
            _stop.Dispose();
        }
    }
}
