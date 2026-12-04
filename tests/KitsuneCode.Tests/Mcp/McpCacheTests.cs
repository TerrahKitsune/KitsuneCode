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

/// <summary>
/// What a server offers while it is down (its cached tools), disconnect, disabled tools, a changed <c>mcp.json</c>, and tool definitions
/// that stay byte for byte the same until the server really changes them.
/// </summary>
public class McpCacheTests
{
    private const string Schema = """{"type":"object","properties":{"text":{"type":"string"}}}""";
    private const string ReorderedSchema = """{"properties":{"text":{"type":"string"}},"type":"object"}""";

    [Fact]
    public async Task Connecting_writes_the_reported_tools_to_the_cache_and_a_list_change_writes_them_again()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        string cache = Path.Combine(rig.CacheDir, "fake.json");

        var cached = JsonDocument.Parse(File.ReadAllText(cache)).RootElement;
        Assert.Equal(["work", "read"], cached.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal("Answers.", cached[0].GetProperty("description").GetString());
        Assert.Equal("object", cached[0].GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.False(rig.Status.ToolsFromCache);

        rig.Tools = [.. rig.Tools, new("write", "Writes.")];
        await rig.Started[0].ToolsChangedAsync();
        await Until(() => File.ReadAllText(cache).Contains("\"write\""));
        await Until(() => rig.Servers.Tools.Any(t => t.Name == "mcp__fake__write"));
    }

    [Fact]
    public async Task A_server_that_fails_to_start_offers_its_cached_tools_and_a_call_tries_to_start_it_once()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        rig.FailStart = true;
        rig.Open(new McpConfig { Servers = { ["fake"] = Rig.Stdio() } });

        Assert.Equal(["mcp__fake__read", "mcp__fake__work"], rig.Servers.Tools.Select(t => t.Name).Order());
        Assert.True(rig.Status.ToolsFromCache);

        // Its tools are known, so getting ready for a turn starts nothing: the first call does.
        await rig.ConnectAsync();
        Assert.Equal(McpServerState.NotStarted, rig.Status.State);
        Assert.Equal(2, rig.Servers.Tools.Count());

        var failed = await rig.CallAsync("work");
        Assert.True(failed.IsError);
        Assert.Contains("MCP server fake could not be started: the server would not start", failed.Output);
        Assert.Equal(McpServerState.Stopped, rig.Status.State);
        Assert.Equal(2, rig.Servers.Tools.Count());

        rig.FailStart = false;
        Assert.Equal("ok", (await rig.CallAsync("work")).Output.Split('\n').Last());
        Assert.False(rig.Status.ToolsFromCache);
    }

    [Fact]
    public async Task A_server_with_no_cache_and_no_connection_offers_nothing()
    {
        await using var rig = new Rig { FailStart = true };
        await rig.ConnectAsync();

        Assert.Empty(rig.Servers.Tools);
    }

    [Fact]
    public async Task A_disconnected_server_keeps_its_tools_a_call_says_it_is_offline_and_does_not_start_it_and_reconnect_brings_it_back()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        string before = rig.Definitions();

        await rig.Servers.DisconnectAsync("fake", CancellationToken.None);

        Assert.Equal(McpServerState.Disconnected, rig.Status.State);
        Assert.Equal(before, rig.Definitions());
        var offline = await rig.CallAsync("work");
        Assert.True(offline.IsError);
        Assert.Equal("mcp__fake__work is offline: the user disconnected the fake server.", offline.Output);
        await rig.ConnectAsync();
        Assert.Single(rig.Started);
        Assert.Empty(rig.Runs);

        await rig.Servers.ReconnectAsync("fake", Rig.Agent, CancellationToken.None);
        Assert.Equal(McpServerState.Connected, rig.Status.State);
        Assert.Equal("ok", (await rig.CallAsync("work")).Output);
        Assert.Equal(before, rig.Definitions());
        Assert.Empty(rig.Notices);
    }

    [Fact]
    public async Task A_disabled_tool_stays_offered_and_a_call_is_refused_without_reaching_the_server()
    {
        var server = Rig.Stdio();
        server.DisabledTools = ["work"];
        await using var rig = new Rig(server: server);
        await rig.ConnectAsync();

        Assert.Contains(rig.Servers.Tools, t => t.Name == "mcp__fake__work");
        var refused = await rig.CallAsync("work");
        Assert.True(refused.IsError);
        Assert.Equal("mcp__fake__work was disabled by the user; don't call it again this session.", refused.Output);
        Assert.Empty(rig.Runs);
        Assert.Equal("ok", (await rig.CallAsync("read")).Output);
    }

    [Fact]
    public async Task Apply_adds_new_servers_unstarted_removes_gone_ones_with_their_tools_and_reconnects_a_changed_one()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();

        await rig.Servers.ApplyAsync(new McpConfig { Servers = { ["fake"] = Rig.Stdio(), ["other"] = Rig.Stdio() } }, CancellationToken.None);
        Assert.Equal(McpServerState.NotStarted, rig.Servers.Status().Single(s => s.Name == "other").State);
        Assert.Single(rig.Started);

        var disabled = Rig.Stdio();
        disabled.DisabledTools = ["work"];
        await rig.Servers.ApplyAsync(new McpConfig { Servers = { ["fake"] = disabled, ["other"] = Rig.Stdio() } }, CancellationToken.None);
        Assert.Single(rig.Started);
        Assert.Contains("disabled by the user", (await rig.CallAsync("work")).Output);

        await rig.Servers.ApplyAsync(new McpConfig { Servers = { ["fake"] = Rig.Stdio("changed"), ["other"] = Rig.Stdio() } }, CancellationToken.None);
        Assert.Equal(2, rig.Started.Count);
        Assert.Equal(McpServerState.Connected, rig.Servers.Status().Single(s => s.Name == "fake").State);
        Assert.Equal("ok", (await rig.CallAsync("work")).Output);

        await rig.Servers.ApplyAsync(new McpConfig { Servers = { ["other"] = Rig.Stdio() } }, CancellationToken.None);
        Assert.Equal(["other"], rig.Servers.Status().Select(s => s.Name));
        Assert.DoesNotContain(rig.Servers.Tools, t => t.Name.StartsWith("mcp__fake__"));
    }

    [Fact]
    public async Task The_same_tools_with_reordered_schema_keys_send_the_same_bytes_and_raise_no_notice()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        string before = rig.Definitions();

        rig.Tools = [new("read", "Reads.", ReorderedSchema), new("work", "Answers.", ReorderedSchema)];
        await rig.Servers.ReconnectAsync("fake", Rig.Agent, CancellationToken.None);
        Assert.Equal(before, rig.Definitions());

        rig.Open(new McpConfig { Servers = { ["fake"] = Rig.Stdio() } });
        string cached = rig.Definitions();
        await rig.ConnectAsync();
        Assert.Equal(cached, rig.Definitions());
        Assert.Empty(rig.Notices);
    }

    [Fact]
    public async Task A_real_change_sends_the_new_definitions_and_raises_one_notice()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        string before = rig.Definitions();

        rig.Tools = [new("work", "Answers better."), new("read", "Reads.")];
        await rig.Started[0].ToolsChangedAsync();
        await Until(() => rig.Notices.Count > 0);

        Assert.NotEqual(before, rig.Definitions());
        Assert.Contains("Answers better.", rig.Definitions());
        Assert.Equal(["fake: tool definitions changed; the prompt cache starts over"], rig.Notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disabled_or_offline_tool_on_ask_is_refused_without_asking_and_an_unattended_run_hears_why(bool canAsk)
    {
        var server = Rig.Stdio();
        server.DisabledTools = ["work"];
        await using var rig = new Rig(server: server);
        await rig.ConnectAsync();
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__*": "ask" } }""", ConfigLoader.JsonOptions)!;
        var prompt = new CountingPrompt(canAsk);
        var box = new GatedToolBox(agent, () => rig.Servers.Tools, new SessionPermissions(), prompt);
        var context = new ToolContext { WorkingFolder = rig.Dir.Path, SessionLogDir = rig.Dir.Path, CallId = "c" };
        var none = JsonSerializer.SerializeToElement(new { });

        var disabled = await box.RunAsync("mcp__fake__work", none, context, CancellationToken.None);
        await rig.Servers.DisconnectAsync("fake", CancellationToken.None);
        var offline = await box.RunAsync("mcp__fake__read", none, context, CancellationToken.None);

        Assert.Equal("mcp__fake__work was disabled by the user; don't call it again this session.", disabled.Output);
        Assert.Equal("mcp__fake__read is offline: the user disconnected the fake server.", offline.Output);
        Assert.Equal(0, prompt.Asked);
        Assert.Empty(rig.Runs);
    }

    [Fact]
    public async Task A_change_to_disabledTools_applies_at_once_while_a_connect_holds_the_lock()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        using var gate = new ManualResetEventSlim();
        var connecting = await HoldTheLockAsync(rig, gate);
        var disabled = Rig.Stdio();
        disabled.DisabledTools = ["work"];

        var apply = rig.Servers.ApplyAsync(new McpConfig { Servers = { ["fake"] = disabled } }, CancellationToken.None);
        bool appliedAtOnce = await Task.WhenAny(apply, Task.Delay(5000, TestContext.Current.CancellationToken)) == apply;
        gate.Set();
        await connecting;

        Assert.True(appliedAtOnce);
        Assert.Equal(["work"], rig.Servers.DisabledTools("fake"));
    }

    [Fact]
    public async Task An_apply_cancelled_while_waiting_for_a_server_that_is_connecting_leaves_that_server_and_what_comes_after_it()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        using var gate = new ManualResetEventSlim();
        var connecting = await HoldTheLockAsync(rig, gate);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // fake is removed, which waits for its connect; web is added after it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Servers.ApplyAsync(new McpConfig { Servers = { ["web"] = Rig.Stdio() } }, cancel.Token));
        gate.Set();
        await connecting;

        Assert.Equal(["fake"], rig.Servers.Status().Select(s => s.Name));
    }

    [Fact]
    public async Task A_server_is_added_without_waiting_for_another_one_that_is_connecting()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        using var gate = new ManualResetEventSlim();
        var connecting = await HoldTheLockAsync(rig, gate);

        var apply = rig.Servers.ApplyAsync(new McpConfig { Servers = { ["fake"] = Rig.Stdio(), ["web"] = Rig.Stdio() } }, CancellationToken.None);
        bool appliedAtOnce = await Task.WhenAny(apply, Task.Delay(5000, TestContext.Current.CancellationToken)) == apply;
        gate.Set();
        await connecting;

        Assert.True(appliedAtOnce);
        Assert.Equal(["fake", "web"], rig.Servers.Status().Select(s => s.Name).Order());
    }

    [Fact]
    public async Task A_server_whose_tools_are_cached_is_started_by_the_first_call_to_one_of_them()
    {
        await using var rig = new Rig();
        await rig.ConnectAsync();
        rig.Open(new McpConfig { Servers = { ["fake"] = Rig.Stdio() } });

        await rig.ConnectAsync();
        Assert.Equal(McpServerState.NotStarted, rig.Status.State);
        Assert.Single(rig.Started);

        Assert.Equal("ok", (await rig.CallAsync("work")).Output);
        Assert.Equal(McpServerState.Connected, rig.Status.State);
        Assert.False(rig.Status.ToolsFromCache);
        Assert.Equal(2, rig.Started.Count);

        Assert.Equal("ok", (await rig.CallAsync("read")).Output);
        Assert.Equal(2, rig.Started.Count);
    }

    [Fact]
    public async Task A_server_that_never_answers_holds_up_no_other_server()
    {
        await using var rig = new Rig();
        rig.Mute.Add("mute");
        rig.Open(new McpConfig { Servers = { ["mute"] = Rig.Stdio(), ["fake"] = Rig.Stdio() } });
        using var cancel = new CancellationTokenSource();

        var ready = rig.Servers.EnsureConnectedAsync(Rig.Agent, _ => { }, cancel.Token);
        await Until(() => rig.Servers.Status().Single(s => s.Name == "fake").State == McpServerState.Connected);

        Assert.Equal("ok", (await rig.CallAsync("work")).Output);
        await rig.Servers.DisconnectAsync("fake", TestContext.Current.CancellationToken);
        Assert.Equal(McpServerState.Connected, (await rig.Servers.ReconnectAsync("fake", Rig.Agent, TestContext.Current.CancellationToken)).State);
        Assert.Equal(McpServerState.Connecting, rig.Servers.Status().Single(s => s.Name == "mute").State);
        Assert.False(ready.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready);
        Assert.Equal(McpServerState.NotStarted, rig.Servers.Status().Single(s => s.Name == "mute").State);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }

    /// <summary>Starts a reconnect that holds the connect lock until the gate opens.</summary>
    private static async Task<Task> HoldTheLockAsync(Rig rig, ManualResetEventSlim gate)
    {
        rig.Gate = gate;
        var connecting = Task.Run(() => rig.Servers.ReconnectAsync("fake", Rig.Agent, CancellationToken.None));
        await Until(() => rig.Servers.Status().Single(s => s.Name == "fake").State == McpServerState.Connecting);
        return connecting;
    }

    /// <summary>An in-process server whose tool list the test sets; <see cref="ToolsChangedAsync"/> tells the client it changed.</summary>
    private sealed class Fake(Rig rig, CancellationToken cancellationToken) : IAsyncDisposable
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
                Capabilities = new ServerCapabilities { Tools = new ToolsCapability { ListChanged = true } },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                    {
                        Tools = [.. rig.Tools.Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = JsonDocument.Parse(t.Schema).RootElement.Clone() })],
                    }),
                    CallToolHandler = (request, _) =>
                    {
                        rig.Runs.Add(request.Params!.Name);
                        return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] });
                    },
                },
            };
            _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
            _run = _server.RunAsync(cancellationToken);
            return new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());
        }

        public Task ToolsChangedAsync() => _server!.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, cancellationToken);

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

    private sealed record FakeTool(string Name, string Description, string Schema = Schema);

    private sealed class Rig : IAsyncDisposable
    {
        public bool FailStart;

        /// <summary>When set, a start waits for it while holding the connect lock, as a slow server does.</summary>
        public ManualResetEventSlim? Gate;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<McpServers> _closed = [];

        public Rig(TempDir? dir = null, McpServerConfig? server = null)
        {
            Dir = dir ?? new TempDir();
            Servers = Open(new McpConfig { Servers = { ["fake"] = server ?? Stdio() } });
        }

        public static AgentConfig Agent => JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__*": "allow" } }""", ConfigLoader.JsonOptions)!;

        public TempDir Dir { get; }

        /// <summary>The servers that start and then answer nothing.</summary>
        public HashSet<string> Mute { get; } = [];
        public List<FakeTool> Tools { get; set; } = [new("work", "Answers."), new("read", "Reads.")];
        public List<string> Runs { get; } = [];
        public List<Fake> Started { get; } = [];
        public List<string> Notices { get; } = [];
        public McpServers Servers { get; private set; } = null!;
        public string CacheDir => Dir.Combine("cache", "mcp");

        public McpServerStatus Status => Servers.Status().Single();

        public static McpServerConfig Stdio(string command = "unused") => new() { Type = McpTransport.Stdio, Command = command, TimeoutMs = 10000 };

        /// <summary>A new session's servers on the same folder, so on the same cache.</summary>
        public McpServers Open(McpConfig config)
        {
            if (Servers is not null)
            {
                _closed.Add(Servers);
            }

            return Servers = new McpServers(config, Dir.Path, new FixedElicitationAnswer("decline"), new FileLog(Dir.Combine("log.txt")), CacheDir)
        {
            TransportFactory = name =>
            {
                Gate?.Wait();
                if (FailStart)
                {
                    throw new InvalidOperationException("the server would not start");
                }

                if (Mute.Contains(name))
                {
                    return new StreamClientTransport(new Pipe().Writer.AsStream(), new Pipe().Reader.AsStream());
                }

                var fake = new Fake(this, _stop.Token);
                Started.Add(fake);
                return fake.Start();
            },
            Notice = Notices.Add,
        };
        }

        public Task ConnectAsync() => Servers.EnsureConnectedAsync(Agent, _ => { }, CancellationToken.None);

        public Task<ToolResult> CallAsync(string tool) =>
            Servers.Tools.Single(t => t.Name == "mcp__fake__" + tool)
                .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), new ToolContext { WorkingFolder = Dir.Path, SessionLogDir = Dir.Path, CallId = "c" }, CancellationToken.None);

        /// <summary>The definitions as a request sends them.</summary>
        public string Definitions() => JsonSerializer.Serialize(new ToolBox(() => Servers.Tools).Definitions.Select(d => new { d.Name, d.Description, Parameters = d.Parameters.GetRawText() }));

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            foreach (var servers in _closed.Append(Servers))
            {
                await servers.DisposeAsync();
            }

            Dir.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class CountingPrompt(bool canAsk) : IPermissionPrompt
    {
        public int Asked;

        public bool CanAsk => canAsk;

        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(PermissionAnswer.AllowOnce);
        }
    }
}
