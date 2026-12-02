using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Tests.Agent;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Testing;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Ui;

/// <summary>The rows of the /agent tools screen, what each key writes, and how a change reaches the agent's file and the open session.</summary>
[Collection("ui")]
public class AgentDialogsTests
{
    private static readonly (string, IReadOnlyList<string>)[] FilesServer = [("files", ["mcp__files__read", "mcp__files__write", "mcp__files__list_dir"])];

    [Fact]
    public void The_rows_are_the_built_in_group_then_each_server_with_its_tools_then_the_hand_written_patterns_with_effective_values()
    {
        var tools = Tools("""
            { "read": "allow", "bash": "ask", "mcp__files__*": "ask", "mcp__files__write": "deny",
              "mcp__files__list_*": "allow", "mcp__*": "deny", "*": "ask" }
            """);

        var rows = AgentDialogs.Rows(tools, ["read", "bash", "glob"], [.. FilesServer, ("web", ["mcp__web__fetch"]), ("idle", [])]);

        Assert.Equal(
            [
                new(ToolRowKind.Heading, "Built-in"),
                new(ToolRowKind.BuiltIn, "read", "allow", "read"),
                new(ToolRowKind.BuiltIn, "bash", "ask", "bash"),
                new(ToolRowKind.BuiltIn, "glob", "ask", "glob"),
                new(ToolRowKind.Server, "files", "ask", "mcp__files__*"),
                new(ToolRowKind.McpTool, "mcp__files__read", "inherit (ask, mcp__files__*)", "mcp__files__read"),
                new(ToolRowKind.McpTool, "mcp__files__write", "deny", "mcp__files__write"),
                new(ToolRowKind.McpTool, "mcp__files__list_dir", "inherit (allow, mcp__files__list_*)", "mcp__files__list_dir"),
                new(ToolRowKind.Server, "web", "inherit (deny, mcp__*)", "mcp__web__*"),
                new(ToolRowKind.McpTool, "mcp__web__fetch", "inherit (deny, mcp__*)", "mcp__web__fetch"),
                new(ToolRowKind.Server, "idle", "inherit (deny, mcp__*)", "mcp__idle__*"),
                new(ToolRowKind.Heading, "Hand-written patterns (edit the file to change them)"),
                new(ToolRowKind.Pattern, "mcp__files__list_*", "allow", "mcp__files__list_*"),
                new(ToolRowKind.Pattern, "mcp__*", "deny", "mcp__*"),
                new(ToolRowKind.Pattern, "*", "ask", "*"),
            ],
            rows);
    }

    [Fact]
    public void A_server_that_is_off_shows_off_on_every_tool_and_an_unlisted_tool_inherits_deny_from_nothing()
    {
        var off = AgentDialogs.Rows(Tools("""{ "mcp__files__*": "off", "mcp__files__read": "allow" }"""), [], FilesServer);
        var none = AgentDialogs.Rows(Tools("{}"), ["read"], FilesServer);

        Assert.Equal(["off", "off", "off", "off"], off.Where(r => r.Kind is ToolRowKind.Server or ToolRowKind.McpTool).Select(r => r.Value));
        Assert.Equal(["deny", "deny", "inherit (deny, unlisted)"], none.Where(r => r.Name is "read" or "files" or "mcp__files__read").Select(r => r.Value));
        Assert.DoesNotContain(none, r => r.Kind == ToolRowKind.Heading && r.Name.StartsWith("Hand-written"));
    }

    [Theory]
    [InlineData("""{ "mcp__*": "allow" }""", "inherit (allow, mcp__*)")]
    [InlineData("""{ "*": "ask" }""", "inherit (ask, *)")]
    [InlineData("""{ "mcp__*": "allow", "mcp__files__*": "deny" }""", "deny")]
    [InlineData("""{ "mcp__files__r*": "allow" }""", "deny")]
    public void A_server_without_an_entry_of_its_own_shows_what_a_broader_wildcard_gives_it(string tools, string value) =>
        Assert.Equal(value, AgentDialogs.Rows(Tools(tools), [], FilesServer).Single(r => r.Kind == ToolRowKind.Server).Value);

    [Theory]

    // built-in tools: allow, ask, deny (removes the entry); off and inherit do nothing
    [InlineData("{}", "BuiltIn", "read", "allow", "read", "allow")]
    [InlineData("""{ "read": "allow" }""", "BuiltIn", "read", "ask", "read", "ask")]
    [InlineData("""{ "read": "allow" }""", "BuiltIn", "read", "deny", "read", null)]
    [InlineData("""{ "read": "allow", "*": "allow" }""", "BuiltIn", "read", "deny", "read", "deny")]
    [InlineData("""{ "read": "allow", "*": "deny" }""", "BuiltIn", "read", "deny", "read", null)]
    [InlineData("""{ "read": "allow" }""", "BuiltIn", "read", "off", null, null)]
    [InlineData("""{ "read": "allow" }""", "BuiltIn", "read", "inherit", null, null)]

    // servers: allow, ask, deny (written) and off; inherit does nothing
    [InlineData("{}", "Server", "mcp__files__*", "allow", "mcp__files__*", "allow")]
    [InlineData("{}", "Server", "mcp__files__*", "ask", "mcp__files__*", "ask")]
    [InlineData("""{ "mcp__files__*": "allow" }""", "Server", "mcp__files__*", "deny", "mcp__files__*", "deny")]
    [InlineData("""{ "mcp__files__*": "allow" }""", "Server", "mcp__files__*", "off", "mcp__files__*", "off")]
    [InlineData("""{ "mcp__files__*": "allow" }""", "Server", "mcp__files__*", "inherit", null, null)]

    // MCP tools: allow, ask, deny (written) and inherit (removes the entry); off does nothing
    [InlineData("""{ "mcp__files__*": "allow" }""", "McpTool", "mcp__files__read", "deny", "mcp__files__read", "deny")]
    [InlineData("{}", "McpTool", "mcp__files__read", "ask", "mcp__files__read", "ask")]
    [InlineData("""{ "mcp__files__read": "ask" }""", "McpTool", "mcp__files__read", "allow", "mcp__files__read", "allow")]
    [InlineData("""{ "mcp__files__read": "ask" }""", "McpTool", "mcp__files__read", "inherit", "mcp__files__read", null)]
    [InlineData("""{ "mcp__files__read": "ask" }""", "McpTool", "mcp__files__read", "off", null, null)]

    // headings and patterns are read-only
    [InlineData("""{ "mcp__*": "allow" }""", "Pattern", "mcp__*", "deny", null, null)]
    [InlineData("{}", "Heading", "", "allow", null, null)]
    public void Each_key_writes_its_value_to_the_rows_key_and_a_key_that_does_not_apply_writes_nothing(string tools, string kind, string key, string action, string? writtenKey, string? writtenValue)
    {
        var write = AgentDialogs.Write(new ToolRow(Enum.Parse<ToolRowKind>(kind), key, string.Empty, key), action, Tools(tools));

        Assert.Equal(writtenKey is null ? null : (writtenKey, writtenValue is null ? null : JsonSerializer.Deserialize<Permission>($"\"{writtenValue}\"", ConfigLoader.JsonOptions)), write);
    }

    [Theory]
    [InlineData("""{ "read": "allow" }""", "BuiltIn", "read", "allow")]
    [InlineData("{}", "BuiltIn", "read", "deny")]
    [InlineData("""{ "mcp__files__*": "off" }""", "Server", "mcp__files__*", "off")]
    [InlineData("{}", "McpTool", "mcp__files__read", "inherit")]
    public void A_key_that_would_leave_the_file_as_it_is_writes_nothing(string tools, string kind, string key, string action) =>
        Assert.Null(AgentDialogs.Write(new ToolRow(Enum.Parse<ToolRowKind>(kind), key, string.Empty, key), action, Tools(tools)));

    [Fact]
    public void Reloading_the_config_reads_an_agent_loaded_by_path_again_instead_of_dropping_it()
    {
        using var h = new SessionHarness();
        string file = Path.Combine(h.Dir, "elsewhere", "mine.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "name": "mine", "tools": { "read": "allow" } }""");
        var services = h.Services();
        services.Config = AgentFile.Add(services.Config, file, out _);
        using var host = new SessionHost(services, h.Sink);

        AgentStore.SetTool(file, "grep", Permission.Ask);
        host.ReloadConfig();

        Assert.Equal(Permission.Ask, host.Config.Agent("mine").Tools["grep"]);
        Assert.Contains("build", host.Config.Agents.Keys);
    }

    [Fact]
    public void T_writes_through_the_tools_screen_and_leaving_it_applies_the_change_to_the_open_session_once_and_a_jsonc_agent_is_refused()
    {
        OnlyOn.Terminal();
        using var h = new SessionHarness(paths =>
        {
            File.WriteAllText(Path.Combine(paths.AgentsDir, "mine.jsonc"), """{ "name": "mine" }""");
        });
        h.Tools.AddRange(BuiltInTools.Create(new AgentConfig(), new ShellConfig(), new FileReadTracker()));
        using var session = h.NewSession();
        var config = h.Services().Config;
        var said = new List<string>();
        int applied = 0;
        string file = session.Agent.Config.File!;

        using IApplication app = Application.Create();
        app.Init(null);
        var dialogs = new AgentDialogs(app, () => config, session, said.Add, () => config = ConfigLoader.Load(h.Paths), () => applied++);
        string? picked = "unset";
        int sessionAgent = -1, mine = -1;
        RunSteps(app,
        [
            (() => true, () => app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
            {
                picked = dialogs.Menu();
                return false;
            })),
            (() => Top(app)?.Title == "Agent" && Rows(app).Count > 0, () =>
            {
                var rows = Rows(app);
                sessionAgent = rows.ToList().FindIndex(r => r.StartsWith(session.Agent.Name + " "));
                mine = rows.ToList().FindIndex(r => r.StartsWith("mine "));
                Press(app, [.. Enumerable.Repeat(Key.CursorUp, rows.Count), .. Enumerable.Repeat(Key.CursorDown, mine), new Key('t')]);
            }),
            (() => said.Count > 0, () =>
            {
                Assert.Equal(["mine.jsonc has comments: edit it by hand, or rename it to .json to manage it here"], said);
                Press(app, [.. Enumerable.Repeat(Key.CursorUp, Rows(app).Count), .. Enumerable.Repeat(Key.CursorDown, sessionAgent), new Key('t')]);
            }),
            (() => Top(app)?.Title == $"Tools of {session.Agent.Name}", () =>
            {
                Assert.Contains(Top(app)!.SubViews.OfType<Label>(), l => l.Text.Contains("the prompt cache starts over"));
                int glob = Rows(app).ToList().FindIndex(r => r.TrimStart().StartsWith("glob "));
                Press(app, [.. Enumerable.Repeat(Key.CursorDown, glob), new Key('k')]);
            }),
            (() => Rows(app).Any(r => r.TrimStart().StartsWith("glob ") && r.EndsWith(" ask")), () =>
            {
                Assert.Equal(Permission.Ask, ConfigLoader.Load(h.Paths).Agent(session.Agent.Name).Tools["glob"]);
                Assert.Equal(0, applied);
                Press(app, Key.Esc);
            }),
            (() => Top(app)?.Title == "Agent", () =>
            {
                Assert.Equal(1, applied);
                Press(app, Key.Esc);
            }),
        ]);

        Assert.Null(picked);
        Assert.Contains("\"glob\": \"ask\"", File.ReadAllText(file));
    }

    [Fact]
    public void C_copies_the_agent_with_a_name_and_a_random_colour_then_opens_its_tools_and_returns_to_the_list_on_it()
    {
        OnlyOn.Terminal();
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var (dialogs, app, said, config) = Menu(h, session);
        using var _ = app;
        var used = config().Agents.Values.Select(a => a.Color).OfType<string>().ToList();
        RunSteps(app,
        [
            OpenMenu(app, dialogs),
            CopyRow(app, "plan"),
            Enter(app, "New agent", "review", prefilled => Assert.Equal("plan-copy", prefilled)),
            (() => Top(app)?.Title == "Colour of review", () =>
            {
                var rows = Rows(app);
                Assert.Equal(0, SelectedRow(app));
                Assert.StartsWith("Random (#", rows[0]);
                Assert.Equal([.. AgentColor.Palette, "Type a hex…", "None (no colour)"], rows.Skip(1));
                Press(app, Key.Enter);
            }),
            (() => Top(app)?.Title == "Tools of review", () => Press(app, Key.Esc)),
            (() => Top(app)?.Title == "Agent", () =>
            {
                Assert.StartsWith("review ", Rows(app)[SelectedRow(app)]);
                Press(app, Key.Esc);
            }),
        ]);

        Assert.Empty(said);
        Assert.True(File.Exists(Path.Combine(h.Paths.AgentsDir, "review.json")));
        var review = config().Agent("review");
        Assert.Contains(review.Color, AgentColor.Palette);
        Assert.DoesNotContain(review.Color, used, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(config().Agent("plan").Description, review.Description);
    }

    [Fact]
    public void A_taken_name_and_a_bad_hex_are_refused_and_asked_again_with_what_was_typed()
    {
        OnlyOn.Terminal();
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var (dialogs, app, said, config) = Menu(h, session);
        using var _ = app;
        RunSteps(app,
        [
            OpenMenu(app, dialogs),
            CopyRow(app, "build"),
            Enter(app, "New agent", "Plan"),
            Enter(
                app,
                "New agent",
                "mine",
                typed =>
                {
                    Assert.Equal("Plan", typed);
                    Assert.Equal(["There is an agent named 'plan' already."], said);
                },
                after: () => said.Count == 1),
            (() => Top(app)?.Title == "Colour of mine", () =>
                Press(app, [.. Enumerable.Repeat(Key.CursorDown, Rows(app).ToList().IndexOf("Type a hex…")), Key.Enter])),
            Enter(app, "Colour of mine", "#12345", prefilled => Assert.Equal("#", prefilled)),
            Enter(
                app,
                "Colour of mine",
                "#123456",
                typed =>
                {
                    Assert.Equal("#12345", typed);
                    Assert.Equal("'#12345' is not a colour: it must be hex, like \"#5fafff\".", said[^1]);
                },
                after: () => said.Count == 2),
            (() => Top(app)?.Title == "Tools of mine", () => Press(app, Key.Esc)),
            (() => Top(app)?.Title == "Agent", () => Press(app, Key.Esc)),
        ]);

        Assert.Equal("#123456", config().Agent("mine").Color);
    }

    [Fact]
    public void Esc_at_the_name_or_at_the_colour_writes_nothing()
    {
        OnlyOn.Terminal();
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var (dialogs, app, said, _) = Menu(h, session);
        using var __ = app;
        var before = Directory.GetFiles(h.Paths.AgentsDir).Order().ToList();
        RunSteps(app,
        [
            OpenMenu(app, dialogs),
            CopyRow(app, "build"),
            (() => Top(app)?.Title == "New agent" && Field(app) is { HasFocus: true }, () => Press(app, Key.Esc)),
            CopyRow(app, "build"),
            Enter(app, "New agent", "later"),
            (() => Top(app)?.Title == "Colour of later", () => Press(app, Key.Esc)),
            (() => Top(app)?.Title == "Agent", () => Press(app, Key.Esc)),
        ]);

        Assert.Empty(said);
        Assert.Equal(before, Directory.GetFiles(h.Paths.AgentsDir).Order());
    }

    private static Dictionary<string, Permission> Tools(string json) => JsonSerializer.Deserialize<Dictionary<string, Permission>>(json, ConfigLoader.JsonOptions)!;

    // A dialog the menu opens runs inside the call that delivered its keys, so the test runs as steps on the UI thread, as McpDialogsTests does.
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

    private static void RunSteps(IApplication app, (Func<bool> When, Action Then)[] steps)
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
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("UI steps failed: " + failure);
        }
    }

    private static TextField? Field(IApplication app) => Top(app)?.SubViews.OfType<TextField>().FirstOrDefault();

    private static int SelectedRow(IApplication app) => Top(app)?.SubViews.OfType<ListView>().FirstOrDefault()?.SelectedItem ?? -1;

    /// <summary>Types over the open text field's prefilled text and presses Enter, once the field has the focus (and <paramref name="after"/> holds).</summary>
    private static (Func<bool> When, Action Then) Enter(IApplication app, string title, string text, Action<string>? check = null, Func<bool>? after = null) =>
        (() => Top(app)?.Title == title && Field(app) is { HasFocus: true } && (after?.Invoke() ?? true), () =>
        {
            check?.Invoke(Field(app)!.Text);
            Field(app)!.Text = text;
            Press(app, Key.Enter);
        });

    private static (AgentDialogs Dialogs, IApplication App, List<string> Said, Func<LoadedConfig> Config) Menu(SessionHarness h, AgentSession session)
    {
        var config = h.Services().Config;
        var said = new List<string>();
        IApplication app = Application.Create();
        app.Init(null);
        var dialogs = new AgentDialogs(app, () => config, session, said.Add, () => config = ConfigLoader.Load(h.Paths), () => { });
        return (dialogs, app, said, () => config);
    }

    private static (Func<bool> When, Action Then) OpenMenu(IApplication app, AgentDialogs dialogs) =>
        (() => true, () => app.AddTimeout(TimeSpan.FromMilliseconds(1), () =>
        {
            dialogs.Menu();
            return false;
        }));

    private static (Func<bool> When, Action Then) CopyRow(IApplication app, string agent) =>
        (() => Top(app)?.Title == "Agent" && Rows(app).Count > 0, () =>
        {
            int row = Rows(app).ToList().FindIndex(r => r.StartsWith(agent + " "));
            Press(app, [.. Enumerable.Repeat(Key.CursorUp, Rows(app).Count), .. Enumerable.Repeat(Key.CursorDown, row), new Key('c')]);
        });
}
