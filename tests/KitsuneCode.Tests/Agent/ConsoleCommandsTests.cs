using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Mcp;

namespace KitsuneCode.Tests.Agent;

public class ConsoleCommandsTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Title_renames_the_session_and_stores_it()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var commands = Commands(session);

        var result = await commands.RunAsync("title", " Fox facts ", Token);

        Assert.Equal("Renamed the session to \"Fox facts\".", result.Text);
        Assert.Equal("Fox facts", session.Info.Title);
        Assert.Equal("Fox facts", h.Store.GetSession(session.Id)!.Title);
        Assert.Equal("title needs the new title.", (await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("title", "  ", Token))).Message);
    }

    [Fact]
    public async Task Undo_takes_back_the_last_turn_and_says_when_there_is_none()
    {
        using var h = new SessionHarness();
        h.Provider.Text("answer");
        using var session = h.NewSession();
        var commands = Commands(session);
        Assert.Equal("Nothing to undo.", (await commands.RunAsync("undo", string.Empty, Token)).Text);

        await session.RunAsync("question", Token);
        var result = await commands.RunAsync("undo", string.Empty, Token);

        Assert.Equal("question", result.Undone!.Prompt);
        Assert.StartsWith("Undid the last turn.", result.Text);
        Assert.Empty(session.Messages);
    }

    [Fact]
    public async Task Clear_empties_the_session_and_keeps_its_title()
    {
        using var h = new SessionHarness();
        h.Provider.Text("answer");
        using var session = h.NewSession();
        await session.RunAsync("question", Token);
        session.Rename("Kept");

        await Commands(session).RunAsync("clear", string.Empty, Token);

        Assert.Empty(session.Messages);
        Assert.Equal("Kept", session.Info.Title);
    }

    [Fact]
    public async Task Cd_tells_the_folder_without_an_argument_and_moves_with_one()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        string processFolder = AppContext.BaseDirectory;
        try
        {
            var commands = Commands(session);
            string repo = Path.Combine(h.Dir, "repo");
            Directory.CreateDirectory(repo);

            Assert.Equal($"Working folder: {h.Folder}", (await commands.RunAsync("cd", string.Empty, Token)).Text);
            Assert.StartsWith($"Working folder: {repo} (was {h.Folder})", (await commands.RunAsync("cd", repo, Token)).Text);
            Assert.Equal($"Already in {repo}.", (await commands.RunAsync("cd", repo, Token)).Text);
            Assert.Equal(repo, session.WorkingFolder);
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    [Fact]
    public async Task Agent_model_and_effort_switch_the_session()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var commands = Commands(session);

        Assert.StartsWith("Agent: plan.", (await commands.RunAsync("agent", "plan", Token)).Text);
        Assert.StartsWith("Model: llama/local.", (await commands.RunAsync("model", "llama/local", Token)).Text);
        Assert.Equal("Reasoning effort: high.", (await commands.RunAsync("effort", "high", Token)).Text);
        Assert.Equal(("plan", "high"), (session.Agent.Name, session.EffectiveEffort));

        await Assert.ThrowsAsync<KitsuneCode.Core.Config.ConfigException>(() => commands.RunAsync("agent", "nope", Token));
        await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("effort", "extreme", Token));
        Assert.Equal("agent needs a name.", (await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("agent", string.Empty, Token))).Message);
    }

    [Fact]
    public async Task Compact_and_continue_start_a_run_through_the_front_end()
    {
        using var h = new SessionHarness();
        h.Provider.Fail(new ProviderException(ProviderErrorKind.Auth, "offline")).Text("answer");
        using var session = h.NewSession();
        await session.RunAsync("question", Token);
        var started = new List<SessionCommand>();
        var commands = Commands(session, startRun: started.Add);

        await commands.RunAsync("compact", string.Empty, Token);
        await commands.RunAsync("continue", string.Empty, Token);

        Assert.Equal([typeof(CompactNow), typeof(ContinueRun)], started.Select(c => c.GetType()));
    }

    [Fact]
    public async Task Continue_keeps_the_refusal_of_a_session_that_has_nothing_to_continue()
    {
        using var h = new SessionHarness();
        h.Provider.Text("answer");
        using var session = h.NewSession();
        await session.RunAsync("question", Token);
        var started = new List<SessionCommand>();

        var refusal = await Assert.ThrowsAsync<SessionException>(() => Commands(session, startRun: started.Add).RunAsync("continue", string.Empty, Token));

        Assert.StartsWith("Nothing to continue", refusal.Message);
        Assert.Empty(started);
    }

    [Fact]
    public async Task A_front_end_that_cannot_start_a_run_refuses_compact()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();

        var refusal = await Assert.ThrowsAsync<SessionException>(() => Commands(session).RunAsync("compact", string.Empty, Token));

        Assert.Equal("This session can't start a run from a command.", refusal.Message);
    }

    [Theory]
    [InlineData("undo", "")]
    [InlineData("clear", "")]
    [InlineData("continue", "")]
    [InlineData("compact", "")]
    [InlineData("cd", ".")]
    [InlineData("agent", "plan")]
    [InlineData("model", "llama/local")]
    [InlineData("effort", "high")]
    [InlineData("mcp", "reconnect fake")]
    public async Task While_a_turn_runs_the_commands_that_change_the_session_are_refused(string name, string argument)
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var started = new List<SessionCommand>();
        var commands = Commands(session, running: true, startRun: started.Add);

        var refusal = await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync(name, argument, Token));

        Assert.Equal(ConsoleCommands.RunInProgress, refusal.Message);
        Assert.Empty(started);
    }

    [Fact]
    public async Task While_a_turn_runs_the_title_and_the_current_folder_still_work_and_a_skill_steers()
    {
        using var skills = new TempDir();
        using var h = new SessionHarness(WithSkill(skills, "fox-facts", "Use fox facts."));
        using var session = h.NewSession();
        var sent = new List<string>();
        var commands = Commands(session, running: true, send: (text, _) =>
        {
            sent.Add(text);
            return Task.FromResult(ControlTarget.Queued);
        });

        await commands.RunAsync("title", "During", Token);
        var folder = await commands.RunAsync("cd", string.Empty, Token);
        var skill = await commands.RunAsync("fox-facts", "are they canids?", Token);

        Assert.Equal(("During", $"Working folder: {h.Folder}"), (session.Info.Title, folder.Text));
        Assert.Equal(["Use fox facts.\n\nare they canids?"], sent);
        Assert.StartsWith("Queued skill fox-facts", skill.Text);
    }

    [Fact]
    public async Task A_built_in_command_wins_over_a_skill_of_the_same_name_and_an_unknown_name_is_refused()
    {
        using var skills = new TempDir();
        using var h = new SessionHarness(WithSkill(skills, "compact", "Skill body."));
        using var session = h.NewSession();
        var sent = new List<string>();
        var started = new List<SessionCommand>();
        var commands = Commands(session, startRun: started.Add, send: (text, _) =>
        {
            sent.Add(text);
            return Task.FromResult(ControlTarget.Started);
        });

        await commands.RunAsync("/Compact", string.Empty, Token);
        var refusal = await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("nosuch", string.Empty, Token));

        Assert.Equal(typeof(CompactNow), Assert.Single(started).GetType());
        Assert.Empty(sent);
        Assert.Equal("Unknown command nosuch.", refusal.Message);
    }

    [Fact]
    public async Task A_skill_sent_to_an_idle_session_starts_a_turn_with_its_instructions_alone_when_given_no_text()
    {
        using var skills = new TempDir();
        using var h = new SessionHarness(WithSkill(skills, "fox-facts", "Use fox facts."));
        using var session = h.NewSession();
        var sent = new List<string>();
        var commands = Commands(session, send: (text, _) =>
        {
            sent.Add(text);
            return Task.FromResult(ControlTarget.Started);
        });

        var result = await commands.RunAsync("fox-facts", string.Empty, Token);

        Assert.Equal(["Use fox facts."], sent);
        Assert.StartsWith("Started a turn with skill fox-facts", result.Text);
    }

    [Fact]
    public async Task Mcp_needs_an_action_and_a_server()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        var commands = Commands(session);

        foreach (string argument in new[] { string.Empty, "connect", "tools fake" })
        {
            var refusal = await Assert.ThrowsAsync<SessionException>(() => commands.RunAsync("mcp", argument, Token));
            Assert.StartsWith("Usage: mcp connect|disconnect|reconnect <server>", refusal.Message);
        }
    }

    [Fact]
    public async Task Mcp_reconnects_and_disconnects_a_server_and_replies_when_it_has_answered()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(paths.McpFile, """{ "servers": { "fake": { "type": "stdio", "command": "unused" } } }"""));
        using var session = h.NewSession();
        session.Mcp.TransportFactory = _ => throw new InvalidOperationException("no server");
        var commands = Commands(session);

        var connect = await commands.RunAsync("mcp", "connect fake", Token);
        Assert.Contains("fake: Failed", connect.Text);
        Assert.Contains("no server", connect.Text);

        var disconnect = await commands.RunAsync("mcp", "disconnect fake", Token);
        Assert.StartsWith("fake is disconnected for this session", disconnect.Text);
        Assert.Equal(McpServerState.Disconnected, session.Mcp.Status().Single().State);
    }

    [Fact]
    public async Task Mcp_reconnect_in_a_window_session_never_signs_in_but_uses_a_saved_sign_in()
    {
        await using var fake = new FakeOAuthServer();
        using var h = new SessionHarness(paths => File.WriteAllText(paths.McpFile, $$"""{ "servers": { "secure": { "type": "http", "url": "{{fake.McpUrl}}" } } }"""))
        {
            McpSignIn = fake.Browser,
        };
        using var session = h.NewSession();
        var commands = Commands(session);

        var unsigned = await commands.RunAsync("mcp", "reconnect secure", Token);

        Assert.Equal("'secure' needs a sign-in, which can only be done in the window: c on 'secure' in /mcp", unsigned.Text);
        Assert.Equal(McpServerState.NeedsSignIn, session.Mcp.Status().Single().State);
        Assert.Equal(0, fake.Browser.Opened);

        await commands.Mcp("connect", "secure", Token, maySignIn: true);
        fake.ExpireAccessTokens();
        var signedIn = await commands.RunAsync("mcp", "connect secure", Token);

        Assert.Equal(McpServerState.Connected, session.Mcp.Status().Single().State);
        Assert.DoesNotContain("needs a sign-in", signedIn.Text, StringComparison.Ordinal);
        Assert.Equal(1, fake.Browser.Opened);
        Assert.Equal(1, fake.Refreshes);
    }

    /// <summary>The configuration of an agent with one skill; the skill files stay in <paramref name="skills"/>, which the test keeps alive.</summary>
    private static Action<KitsunePaths> WithSkill(TempDir skills, string name, string body)
    {
        skills.File($"skills/{name}/SKILL.md", $"---\nname: {name}\ndescription: A skill\n---\n{body}");
        string folder = skills.Combine("skills").Replace('\\', '/');
        return paths => File.WriteAllText(Path.Combine(paths.AgentsDir, "build.json"), "{ \"name\": \"build\", \"systemPrompt\": \"p\", \"skills\": [\"" + folder + "\"] }");
    }

    private static ConsoleCommands Commands(AgentSession session, bool running = false, Func<string, CancellationToken, Task<string>>? send = null, Action<SessionCommand>? startRun = null) =>
        new(session, () => running, send ?? ((_, _) => Task.FromResult(ControlTarget.Started)), startRun);
}
