using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Tests.Agent;
using KitsuneCode.Tests.Mcp;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>How the add-server dialog reads a command line, how a tool is shown in full, and how a change reaches the open session.</summary>
[Collection("ui")]
public class McpDialogsTests
{
    [Theory]
    [InlineData("kitsune --mcp", new[] { "kitsune", "--mcp" })]
    [InlineData("  npx   -y  pkg  ", new[] { "npx", "-y", "pkg" })]
    [InlineData("\"C:\\Program Files\\k\\k.exe\" 'a b' c\"d e\"f", new[] { "C:\\Program Files\\k\\k.exe", "a b", "cd ef" })]
    [InlineData("tool \"\"", new[] { "tool", "" })]
    [InlineData("", new string[0])]
    public void A_command_line_splits_on_spaces_outside_quotes_and_keeps_backslashes(string line, string[] words) =>
        Assert.Equal(words, McpDialogs.SplitCommandLine(line));

    [Fact]
    public void A_tool_shows_its_whole_description_and_each_parameter_with_type_requirement_and_description()
    {
        var schema = JsonDocument.Parse("""
            { "type": "object", "required": ["path"], "properties": {
                "path": { "type": "string", "description": "The file to read, absolute or relative to the working folder." },
                "limit": { "type": ["integer", "null"] },
                "mode": {} } }
            """).RootElement;
        var tool = new McpReportedTool("read_file", "Reads a file.\nLong files are cut.", schema);

        Assert.Equal(
            [
                "Reads a file.", "Long files are cut.", string.Empty,
                "Parameters:",
                "  path  string  required", "      The file to read, absolute or", "      relative to the working folder.",
                "  limit  integer|null  optional",
                "  mode  any  optional",
            ],
            McpDialogs.ToolText(tool, 40));
    }

    [Fact]
    public void A_tool_without_parameters_or_description_says_so() =>
        Assert.Equal(["(no description)", string.Empty, "No parameters."], McpDialogs.ToolText(new McpReportedTool("ping", null, JsonDocument.Parse("""{"type":"object"}""").RootElement), 40));

    [Fact]
    public async Task A_disabled_tool_applies_at_once_and_a_change_whose_apply_is_cancelled_is_saved_and_said_not_applied()
    {
        OnlyOn.Terminal();
        using var h = new SessionHarness(paths =>
        {
            File.WriteAllText(paths.McpFile, """{ "servers": { "fake": { "type": "stdio", "command": "unused" } } }""");
            Directory.CreateDirectory(paths.McpCacheDir);
            File.WriteAllText(Path.Combine(paths.McpCacheDir, "fake.json"), """[{ "name": "work", "description": "Works.", "inputSchema": { "type": "object" } }]""");
        });
        using var session = h.NewSession();

        // A server that is slow to start holds the connect lock, as a background /mcp reconnect can.
        using var gate = new ManualResetEventSlim();
        session.Mcp.TransportFactory = _ =>
        {
            gate.Wait();
            throw new InvalidOperationException("no server");
        };
        var connecting = Task.Run(() => session.Mcp.ReconnectAsync("fake", session.Agent.Config, CancellationToken.None), TestContext.Current.CancellationToken);
        var said = new List<string>();

        using IApplication app = Application.Create();
        app.Init(null);
        var dialogs = new McpDialogs(app, h.Paths, session, new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(string.Empty), null), said.Add, () => { });
        (Func<bool> When, Action Then)[] steps =
        [
            (() => session.Mcp.Status().Single().State == McpServerState.Connecting, () => app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
            {
                dialogs.Menu();
                return false;
            })),
            (() => Top(app)?.Title == "MCP servers" && Rows(app).Count > 0, () => Press(app, Key.Enter)),
            (() => Top(app)?.Title == "Tools of fake", () => Press(app, new Key('d'))),
            (() => Top(app)?.Title == "Tools of fake" && Rows(app)[0].StartsWith("disabled"), () =>
            {
                Assert.False(connecting.IsCompleted);
                Assert.Equal(["work"], session.Mcp.DisabledTools("fake"));
                Assert.Contains("disabledTools", File.ReadAllText(h.Paths.McpFile));
                Press(app, Key.Esc);
            }),

            // Removing the server waits for its connect. The confirmation's focus starts on Cancel, so the answer is moved to Remove first.
            (() => Top(app)?.Title == "MCP servers" && Rows(app).Count > 0, () => Press(app, new Key('r'))),
            (() => Top(app)?.Title == "Remove MCP server", () => Press(app, Key.CursorLeft, Key.Enter)),
            (() => Shows(app, "Applying the change"), () => Press(app, Key.Esc)),
            (() => Top(app)?.Title == "MCP servers" && said.Count > 0, () =>
            {
                Assert.Equal([McpDialogs.NotApplied], said);
                Assert.DoesNotContain("\"fake\"", File.ReadAllText(h.Paths.McpFile));
                Assert.Contains(session.Mcp.Status(), s => s.Name == "fake");
                Press(app, Key.Esc);
            }),
        ];
        var failure = RunSteps(app, steps);
        gate.Set();
        await connecting;

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("UI steps failed: " + failure);
        }
    }

    [Fact]
    public async Task A_server_needing_a_sign_in_is_listed_so_c_signs_in_and_s_signs_out_only_when_signed_in()
    {
        OnlyOn.Terminal();
        await using var fake = new FakeOAuthServer();
        using var h = new SessionHarness(paths => File.WriteAllText(paths.McpFile, $$"""{ "servers": { "secure": { "type": "http", "url": "{{fake.McpUrl}}" } } }"""))
        {
            McpSignIn = fake.Browser,
        };
        using var session = h.NewSession();
        var wanting = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__secure__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await session.Mcp.EnsureConnectedAsync(wanting, _ => { }, TestContext.Current.CancellationToken);
        string oauthFile = Path.Combine(h.Paths.OAuthDir, "secure.json");
        var said = new List<string>();

        using IApplication app = Application.Create();
        app.Init(null);
        var dialogs = new McpDialogs(app, h.Paths, session, new ConsoleCommands(session, () => false, (_, _) => Task.FromResult(string.Empty), null), said.Add, () => { });
        (Func<bool> When, Action Then)[] steps =
        [
            (() => true, () => app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
            {
                dialogs.Menu();
                return false;
            })),
            (() => Top(app)?.Title == "MCP servers" && Rows(app).Count > 0, () =>
            {
                Assert.Contains("needs sign-in", Rows(app)[0]);
                Assert.DoesNotContain("signed in", Rows(app)[0]);

                // Nothing to sign out of yet.
                Press(app, new Key('s'));
            }),
            (() => Top(app)?.Title == "MCP servers", () =>
            {
                Assert.Empty(said);
                Assert.Equal(McpServerState.NeedsSignIn, session.Mcp.Status().Single().State);
                Press(app, new Key('c'));
            }),
            (() => Top(app)?.Title == "MCP servers" && Rows(app)[0].Contains("signed in"), () =>
            {
                Assert.Contains("connected", Rows(app)[0]);
                Assert.Equal(1, fake.Browser.Opened);
                Assert.True(File.Exists(oauthFile));
                Press(app, new Key('s'));
            }),
            (() => Top(app)?.Title == "MCP servers" && said.Count > 0, () =>
            {
                Assert.Equal(["Signed out of secure. c signs in again."], said);
                Assert.DoesNotContain("signed in", Rows(app)[0]);
                Assert.Contains("disconnected", Rows(app)[0]);
                Assert.False(File.Exists(oauthFile));
                Assert.Equal(2, fake.Revoked.Count);
                Press(app, Key.Esc);
            }),
        ];
        var failure = RunSteps(app, steps);

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("UI steps failed: " + failure);
        }
    }

    /// <summary>Runs each step on the UI thread once its condition holds, then closes what is open; the first failure, or null.</summary>
    private static Exception? RunSteps(IApplication app, (Func<bool> When, Action Then)[] steps)
    {
        Exception? failure = null;
        int next = 0, ticks = 0;
        app.AddTimeout(TimeSpan.FromMilliseconds(50), () =>
        {
            try
            {
                if (++ticks > 400)
                {
                    throw new TimeoutException($"step {next + 1} never came about; on screen: {Top(app)?.Title} {string.Join(" | ", Rows(app))}");
                }

                if (next < steps.Length && steps[next].When())
                {
                    steps[next++].Then();
                }

                if (next < steps.Length || Top(app) is not null)
                {
                    return true;
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            app.AddTimeout(TimeSpan.FromMilliseconds(20), () =>
            {
                if (Top(app) is { } open)
                {
                    open.RequestStop();
                    return true;
                }
                app.RequestStop();
                return false;
            });
            return false;
        });
        using var window = new Window();
        app.Run(window);
        return failure;
    }

    // A dialog the menu opens runs inside the call that delivered its keys, so the test runs as steps on the UI thread, as ChatWindowTests does.
    private static void Press(IApplication app, params Key[] keys) =>
        app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
        {
            foreach (var key in keys)
            {
                app.InjectKey(key);
            }
            return false;
        });

    private static Dialog? Top(IApplication app) => app.TopRunnableView as Dialog;

    private static IReadOnlyList<string> Rows(IApplication app) =>
        Top(app)?.SubViews.OfType<ListView>().FirstOrDefault()?.Source?.ToList().Cast<object>().Select(r => r.ToString()!).ToList() ?? [];

    private static bool Shows(IApplication app, string text) =>
        Top(app) is { } dialog && (dialog.Text.Contains(text) || dialog.SubViews.OfType<Label>().Any(l => l.Text.Contains(text)));
}
