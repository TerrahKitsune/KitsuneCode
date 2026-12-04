using System.IO.Pipelines;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Core.Tools.Commands;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KitsuneCode.Tests.Tools;

/// <summary>A command: the model's arguments written into the parameters of the tool it wraps, and that tool run.</summary>
public class CommandToolTests
{
    internal const string CreateDir = """
        "commands": {
          "create_dir": {
            "description": "Create a folder",
            "tool": "bash",
            "arguments": { "dir": { "type": "path", "description": "The folder" } },
            "parameters": { "command": "mkdir {@dir}" }
          }
        }
        """;

    internal const string Say = """
        "speak": { "description": "Say it", "tool": "mcp__fake__say", "arguments": { "words": { "type": "string", "quote": "\"", "escape": "\\" } }, "parameters": { "text": "<{@words}>" } }
        """;

    // ---- writing a value
    [Theory]
    [InlineData("he said \"hello\" to me", "\"", "\\", "\"he said \\\"hello\\\" to me\"")]
    [InlineData("it's time", "'", "'", "'it''s time'")]
    [InlineData("C:\\dir\\", "\"", "\\", "\"C:\\\\dir\\\\\"")]
    [InlineData("a\"b", "\"", "\\\\", "\"a\\\\\"b\"")]
    [InlineData("plain", "\"", null, "\"plain\"")]
    [InlineData("a\"b", null, "\\", "a\"b")]
    [InlineData("a\"b", null, null, "a\"b")]
    public void A_string_is_written_with_the_quote_and_escape_of_the_author(string value, string? quote, string? escape, string expected) =>
        Assert.Equal(expected, CommandText.Quoted(value, quote, escape));

    [Fact]
    public void A_shell_word_is_one_word_whatever_it_contains()
    {
        Assert.Equal("'a b \"c\" $(echo hi)'", CommandText.ShellWord("a b \"c\" $(echo hi)", ShellKind.Bash));
        Assert.Equal("'it'\\''s'", CommandText.ShellWord("it's", ShellKind.Bash));
        Assert.Equal("'it''s'", CommandText.ShellWord("it's", ShellKind.PowerShell));
        Assert.Equal("'a\u2018\u2018b\u2019\u2019'", CommandText.ShellWord("a\u2018b\u2019", ShellKind.PowerShell));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shell_value_with_spaces_quotes_and_substitutions_arrives_as_one_word_in_the_real_shell(bool powerShell)
    {
        if (powerShell)
        {
            OnlyOn.Windows();
        }

        using var dir = new TempDir();
        var shell = powerShell ? new ShellConfig { Kind = ShellKind.PowerShell, Path = ShellDetector.PowerShellPath } : ShellDetector.Detect();
        var bash = new BashTool(shell, [], new OutputLimits());
        string show = powerShell ? "& { param($x) \"<$x>\" } {@w}" : "printf '<%s>' {@w}";
        var command = new CommandConfig
        {
            Tool = "bash",
            Arguments = { ["w"] = new() { Type = "shell" } },
            Parameters = { ["command"] = JsonSerializer.SerializeToElement(show) },
        };
        var tool = new CommandTool("show", command, n => n == "bash" ? bash : null);

        string value = powerShell ? "a b \"c\" 'd' $(echo hi) `x ; & y" : "a b \"c\" 'd' $(echo hi) `echo hi` ; & y \\ end";
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { w = value }), Context(dir), CancellationToken.None);

        Assert.Equal($"<{value}>", result.Output);
    }

    [Fact]
    public async Task A_typographic_single_quote_in_a_shell_value_does_not_end_the_word_in_powershell()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        var bash = new BashTool(new ShellConfig { Kind = ShellKind.PowerShell, Path = ShellDetector.PowerShellPath }, [], new OutputLimits());
        var command = new CommandConfig
        {
            Tool = "bash",
            Arguments = { ["w"] = new() { Type = "shell" } },
            Parameters = { ["command"] = JsonSerializer.SerializeToElement("& { param($x) \"$($x.Length)\" } {@w}") },
        };
        string value = "a ‘; Write-Output pwned; ’ b";
        var result = await new CommandTool("show", command, n => n == "bash" ? bash : null)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { w = value }), Context(dir), CancellationToken.None);

        Assert.Equal(value.Length.ToString(), result.Output);
    }

    [Fact]
    public void The_schema_has_a_property_per_argument_and_requires_those_without_a_default()
    {
        var tool = new CommandTool(
            "run",
            Config("""
            {
              "description": "Runs it",
              "tool": "bash",
              "arguments": {
                "dir": { "type": "path", "description": "The folder" },
                "flags": { "type": "shell", "description": "Options" },
                "note": { "type": "string", "default": "x" },
                "times": { "type": "number", "description": "How often", "default": 3 }
              },
              "parameters": { "command": "run {@dir} {@flags} {@note} {@times}" }
            }
            """),
            _ => null);

        Assert.Equal("run", tool.Name);
        Assert.Equal("Runs it", tool.Description);
        var schema = tool.Parameters;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        var properties = schema.GetProperty("properties");
        Assert.Equal("string", properties.GetProperty("dir").GetProperty("type").GetString());
        Assert.Equal("The folder", properties.GetProperty("dir").GetProperty("description").GetString());
        Assert.Equal("string", properties.GetProperty("flags").GetProperty("type").GetString());
        Assert.Equal("x", properties.GetProperty("note").GetProperty("default").GetString());
        Assert.False(properties.GetProperty("note").TryGetProperty("description", out _));
        Assert.Equal("number", properties.GetProperty("times").GetProperty("type").GetString());
        Assert.Equal(3, properties.GetProperty("times").GetProperty("default").GetInt32());
        Assert.Equal(["dir", "flags"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public void A_command_whose_arguments_all_have_defaults_requires_nothing()
    {
        var tool = new CommandTool("run", Config("""{ "tool": "bash", "arguments": { "a": { "type": "string", "default": "x" } }, "parameters": { "command": "{@a}" } }"""), _ => null);
        Assert.False(tool.Parameters.TryGetProperty("required", out _));
    }

    [Fact]
    public async Task Placeholders_in_text_are_written_with_their_quote_and_escape()
    {
        using var dir = new TempDir();
        var received = await Filled(
            """
            {
              "tool": "capture",
              "arguments": {
                "file": { "type": "path", "quote": "\"", "escape": "\\" },
                "who": { "type": "string", "quote": "\"", "escape": "\\" },
                "name": { "type": "string", "quote": "'", "escape": "'" },
                "n": { "type": "number", "quote": "\"" }
              },
              "parameters": { "code": "io.open({@file}, 'w'); say({@who}); sql({@name}); n={@n}", "other": 5 }
            }
            """,
            new { file = "sub\\file.txt", who = "he said \"hi\"", name = "it's", n = 123 },
            dir);

        string file = Path.Combine(dir.Path, "sub", "file.txt").Replace('\\', '/');
        Assert.Equal($"io.open(\"{file}\", 'w'); say(\"he said \\\"hi\\\"\"); sql('it''s'); n=\"123\"", received.GetProperty("code").GetString());
        Assert.Equal(5, received.GetProperty("other").GetInt32());
    }

    [Fact]
    public async Task A_placeholder_that_is_a_whole_parameter_passes_the_value_itself()
    {
        using var dir = new TempDir();
        var received = await Filled(
            """
            {
              "tool": "capture",
              "arguments": { "n": { "type": "number", "quote": "\"" }, "dir": { "type": "path" }, "s": { "type": "string", "quote": "'" } },
              "parameters": { "timeout": "{@n}", "workdir": "{@dir}", "text": "{@s}", "nested": { "list": ["{@n}", "a {@s}"] } }
            }
            """,
            new { n = 42, dir = "sub", s = "x" },
            dir);

        Assert.Equal(JsonValueKind.Number, received.GetProperty("timeout").ValueKind);
        Assert.Equal(42, received.GetProperty("timeout").GetInt32());
        Assert.Equal(Path.Combine(dir.Path, "sub").Replace('\\', '/'), received.GetProperty("workdir").GetString());
        Assert.Equal("x", received.GetProperty("text").GetString());
        var list = received.GetProperty("nested").GetProperty("list");
        Assert.Equal(42, list[0].GetInt32());
        Assert.Equal("a 'x'", list[1].GetString());
    }

    [Fact]
    public async Task A_missing_argument_takes_its_default_and_a_required_one_is_an_error()
    {
        using var dir = new TempDir();
        const string Json = """
            { "tool": "capture", "arguments": { "a": { "type": "string" }, "b": { "type": "number", "default": 7 } }, "parameters": { "x": "{@a}-{@b}" } }
            """;
        var received = await Filled(Json, new { a = "one" }, dir);
        Assert.Equal("one-7", received.GetProperty("x").GetString());

        var tool = new CommandTool("c", Config(Json), n => new Capture());
        var error = await Assert.ThrowsAsync<ToolArgumentException>(() => tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { }), Context(dir), CancellationToken.None));
        Assert.Equal("The required parameter 'a' is missing.", error.Message);
    }

    [Theory]
    [InlineData("""{ "n": "12abc" }""", "must be a number")]
    [InlineData("""{ "n": true }""", "must be a number")]
    [InlineData("""{ "n": "1; rm x" }""", "must be a number")]
    public async Task A_number_must_be_a_number(string args, string problem)
    {
        using var dir = new TempDir();
        var tool = new CommandTool("c", Config("""{ "tool": "capture", "arguments": { "n": { "type": "number" } }, "parameters": { "x": "{@n}" } }"""), _ => new Capture());
        var error = await Assert.ThrowsAsync<ToolArgumentException>(() => tool.ExecuteAsync(JsonDocument.Parse(args).RootElement, Context(dir), CancellationToken.None));
        Assert.Contains(problem, error.Message);
    }

    [Fact]
    public async Task A_number_given_as_digits_in_a_string_is_accepted()
    {
        using var dir = new TempDir();
        var received = await Filled("""{ "tool": "capture", "arguments": { "n": { "type": "number" } }, "parameters": { "x": "{@n}" } }""", new { n = " 2.5 " }, dir);
        Assert.Equal(2.5, received.GetProperty("x").GetDouble());
    }

    [Fact]
    public async Task A_string_argument_that_is_not_a_string_and_an_empty_path_are_errors()
    {
        using var dir = new TempDir();
        var tool = new CommandTool("c", Config("""{ "tool": "capture", "arguments": { "s": { "type": "string" }, "p": { "type": "path" } }, "parameters": { "x": "{@s}{@p}" } }"""), _ => new Capture());
        var notString = await Assert.ThrowsAsync<ToolArgumentException>(() => tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { s = 1, p = "a" }), Context(dir), CancellationToken.None));
        Assert.Contains("'s' must be a string", notString.Message);
        var empty = await Assert.ThrowsAsync<ToolArgumentException>(() => tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { s = "x", p = " " }), Context(dir), CancellationToken.None));
        Assert.Contains("'p' must not be empty", empty.Message);
    }

    [Fact]
    public void The_paths_of_a_call_are_its_path_arguments_resolved_from_the_working_folder()
    {
        using var dir = new TempDir();
        var tool = new CommandTool("c", Config("""{ "tool": "capture", "arguments": { "a": { "type": "path" }, "s": { "type": "string" } }, "parameters": { "x": "{@a}{@s}" } }"""), _ => null);
        var paths = tool.Paths(JsonSerializer.SerializeToElement(new { a = "sub/f.txt", s = "../not-a-path" }), dir.Path);
        Assert.Equal([Path.Combine(dir.Path, "sub", "f.txt")], paths);
    }

    [Fact]
    public async Task With_bash_denied_a_command_that_wraps_it_runs_and_a_direct_bash_call_is_refused_like_an_unknown_tool()
    {
        var (box, dir, context) = Box(Agent($$"""{ "name": "t", "tools": { "read": "allow", "bash": "deny" }, {{CreateDir}} }"""));
        using (dir)
        {
            Assert.Equal(["create_dir", "read"], box.Definitions.Select(d => d.Name).Order());

            var made = await box.RunAsync("create_dir", JsonSerializer.SerializeToElement(new { dir = "a folder with spaces" }), context, CancellationToken.None);
            Assert.False(made.IsError, made.Output);
            Assert.True(Directory.Exists(dir.Combine("a folder with spaces")));

            var direct = await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "mkdir other" }), context, CancellationToken.None);
            Assert.StartsWith("Unknown tool 'bash'", direct.Output);
            Assert.False(Directory.Exists(dir.Combine("other")));
        }
    }

    [Fact]
    public async Task A_command_needs_no_entry_in_tools_and_a_path_it_creates_with_odd_characters_stays_one_argument()
    {
        var (box, dir, context) = Box(Agent($$"""{ "name": "t", {{CreateDir}} }"""));
        using (dir)
        {
            Assert.Equal(["create_dir"], box.Definitions.Select(d => d.Name));
            var made = await box.RunAsync("create_dir", JsonSerializer.SerializeToElement(new { dir = "it's $(x) & y" }), context, CancellationToken.None);
            Assert.False(made.IsError, made.Output);
            Assert.True(Directory.Exists(dir.Combine("it's $(x) & y")));
        }
    }

    [Fact]
    public async Task The_repeat_guard_counts_a_command_by_its_own_name_and_arguments()
    {
        var (box, dir, context) = Box(Agent($$"""{ "name": "t", "repeatLimit": 2, {{CreateDir}} }"""));
        using (dir)
        {
            var args = JsonSerializer.SerializeToElement(new { dir = "same" });
            Assert.False((await box.RunAsync("create_dir", args, context, CancellationToken.None)).Denied);
            Assert.False((await box.RunAsync("create_dir", args, context, CancellationToken.None)).Denied);
            var third = await box.RunAsync("create_dir", args, context, CancellationToken.None);
            Assert.True(third.Denied);
            Assert.Contains("this create_dir call is identical to the previous 2", third.Output);
        }
    }

    [Fact]
    public async Task A_command_for_a_tool_that_is_not_there_is_not_offered()
    {
        var (box, dir, context) = Box(Agent("""
            { "name": "t", "commands": { "fetch": { "tool": "webfetch", "arguments": { "u": { "type": "string" } }, "parameters": { "url": "{@u}" } } } }
            """));
        using (dir)
        {
            Assert.Empty(box.Definitions);
            Assert.StartsWith("Unknown tool 'fetch'", (await box.RunAsync("fetch", JsonSerializer.SerializeToElement(new { u = "x" }), context, CancellationToken.None)).Output);
        }
    }

    [Fact]
    public async Task A_server_only_a_command_wraps_is_connected_and_the_command_runs_its_tool_though_no_tool_is_listed()
    {
        var (box, servers, fake, dir, context, notices) = await McpBox(Say);
        using (dir)
        await using (servers)
        {
            Assert.Empty(box.Definitions);
            await box.PrepareAsync(CancellationToken.None);

            Assert.Equal(McpServerState.Connected, servers.Status().Single().State);
            Assert.Equal(["speak"], box.Definitions.Select(d => d.Name));
            var result = await box.RunAsync("speak", JsonSerializer.SerializeToElement(new { words = "hi \"there\"" }), context, CancellationToken.None);
            Assert.Equal("said <\"hi \\\"there\\\"\">", result.Output);
            Assert.Empty(notices);
            await fake.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_server_that_is_off_is_not_started_even_for_a_command_and_the_command_and_its_tool_get_the_off_error()
    {
        var (box, servers, fake, dir, context, _) = await McpBox(Say, agentTools: """{ "mcp__fake__*": "off", "mcp__fake__say": "allow" }""");
        using (dir)
        await using (servers)
        await using (fake)
        {
            await box.PrepareAsync(CancellationToken.None);

            Assert.Equal(McpServerState.NotStarted, servers.Status().Single().State);
            Assert.Empty(box.Definitions);
            var command = await box.RunAsync("speak", JsonSerializer.SerializeToElement(new { words = "hi" }), context, CancellationToken.None);
            var direct = await box.RunAsync("mcp__fake__say", JsonSerializer.SerializeToElement(new { text = "hi" }), context, CancellationToken.None);
            Assert.Equal(("speak is offline: the fake server is off for this agent.", true), (command.Output, command.IsError));
            Assert.Equal(("mcp__fake__say is offline: the fake server is off for this agent.", true), (direct.Output, direct.IsError));
            Assert.Equal(McpServerState.NotStarted, servers.Status().Single().State);
        }
    }

    [Theory]
    [InlineData("""{ "tool": "mcp__fake__nothere", "arguments": {}, "parameters": { "text": "x" } }""", "the MCP tool mcp__fake__nothere does not exist")]
    [InlineData("""{ "tool": "mcp__fake__say", "arguments": {}, "parameters": { "txt": "x" } }""", "the tool mcp__fake__say has no parameter 'txt'")]
    public async Task A_command_for_an_mcp_tool_the_connected_server_lacks_is_left_out_with_a_warning(string command, string problem)
    {
        var (box, servers, fake, dir, _, notices) = await McpBox($"\"broken\": {command}, {Say}");
        using (dir)
        await using (servers)
        {
            await box.PrepareAsync(CancellationToken.None);
            await box.PrepareAsync(CancellationToken.None);

            Assert.Equal(["speak"], box.Definitions.Select(d => d.Name));
            string warning = Assert.Single(notices);
            Assert.Contains("commands.broken: " + problem, warning);
            await fake.DisposeAsync();
        }
    }

    internal static ToolContext Context(TempDir dir) => new() { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c1" };

    // ---- an agent's commands in its toolbox
    internal static AgentConfig Agent(string json)
    {
        using var dir = new TempDir();
        return ConfigLoader.ReadAgent(dir.File("agent.json", json));
    }

    internal static (GatedToolBox Box, TempDir Dir, ToolContext Context) Box(AgentConfig agent, Func<IEnumerable<ITool>>? extra = null, Func<CancellationToken, Task>? prepare = null, Action<string>? notify = null, IPermissionPrompt? prompt = null)
    {
        var dir = new TempDir();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new FileReadTracker());
        var box = new GatedToolBox(agent, () => tools.Concat(extra?.Invoke() ?? []), new SessionPermissions(), prompt ?? new DenyingPermissionPrompt(), prepare, notify: notify);
        return (box, dir, Context(dir));
    }

    internal static async Task<(GatedToolBox Box, McpServers Servers, SayingServer Fake, TempDir Dir, ToolContext Context, List<string> Notices)> McpBox(string commands, IElicitationHandler? elicitation = null, SayingServer? server = null, string agentTools = """{ "mcp__other__*": "deny" }""", int timeoutMs = 10000)
    {
        var agent = Agent($$"""{ "name": "t", "tools": {{agentTools}}, "commands": { {{commands}} } }""");
        var dir = new TempDir();
        var fake = server ?? new SayingServer();
        var config = new McpConfig { Servers = { ["fake"] = new McpServerConfig { Type = McpTransport.Stdio, Command = "unused", TimeoutMs = timeoutMs } } };
        var servers = new McpServers(config, dir.Path, elicitation ?? new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt"))) { TransportFactory = _ => fake.Start() };
        var notices = new List<string>();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new FileReadTracker());
        var box = new GatedToolBox(
            agent,
            () => tools.Concat(servers.Tools),
            new SessionPermissions(),
            new DenyingPermissionPrompt(),
            ct => servers.EnsureConnectedAsync(agent, notices.Add, ct),
            notify: notices.Add);
        return (box, servers, fake, dir, Context(dir), notices);
    }

    // ---- the tool the model sees
    private static CommandConfig Config(string json) => JsonSerializer.Deserialize<CommandConfig>(json, ConfigLoader.JsonOptions)!;

    private static async Task<JsonElement> Filled(string commandJson, object args, TempDir dir)
    {
        var capture = new Capture();
        var tool = new CommandTool("c", Config(commandJson), n => n == "capture" ? capture : null);
        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(args), Context(dir), CancellationToken.None);
        Assert.Equal("captured", result.Output);
        return capture.Received!.Value;
    }

    // ---- MCP tools

    /// <summary>An in-process MCP server with one tool, <c>say</c>, that answers with its <c>text</c> argument.</summary>
    internal sealed class SayingServer(Func<McpServer, ElicitRequestParams, CancellationToken, Task<string>>? elicit = null) : IAsyncDisposable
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
                        Tools = [new Tool { Name = "say", Description = "Says it.", InputSchema = JsonDocument.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""").RootElement.Clone() }],
                    }),
                    CallToolHandler = async (request, ct) =>
                    {
                        string said = "said " + request.Params!.Arguments!["text"].GetString();
                        if (elicit is not null)
                        {
                            said += " " + await elicit(request.Server, new ElicitRequestParams { Message = "Which?", RequestedSchema = new() }, ct);
                        }

                        return new CallToolResult { Content = [new TextContentBlock { Text = said }] };
                    },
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

    // ---- filling in the parameters
    private sealed class Capture(string name = "capture") : ITool
    {
        public string Name => name;
        public string Description => string.Empty;
        public JsonElement Parameters => JsonSerializer.SerializeToElement(new { type = "object" });
        public JsonElement? Received { get; private set; }

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            Received = input.Clone();
            return Task.FromResult(new ToolResult("captured"));
        }
    }
}
