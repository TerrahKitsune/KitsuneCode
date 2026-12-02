using KitsuneCode.Cli.Commands;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;
using KitsuneCode.Tests.Agent;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Cli;

/// <summary>What the <c>kc</c> commands do with their arguments, a database they can't use and text that is not theirs.</summary>
public class KcCommandsTests
{
    [Fact]
    public void A_double_dash_after_the_id_makes_the_rest_text_and_one_inside_the_text_is_text_too()
    {
        var plain = ControlCommands.Parse(["send", "ses_1", "--", "--wait", "go"]);
        var inside = ControlCommands.Parse(["send", "ses_1", "a", "--", "b", "--wait"]);

        Assert.False(plain.Wait);
        Assert.Equal(["ses_1", "--wait", "go"], plain.Positionals);
        Assert.True(inside.Wait);
        Assert.Equal(["ses_1", "a", "--", "b"], inside.Positionals);
    }

    [Fact]
    public void Kc_command_takes_everything_after_the_command_name_as_its_argument()
    {
        var parsed = ControlCommands.Parse(["command", "ses_1", "title", "Fix", "the", "bug", "--json"]);
        var literal = ControlCommands.Parse(["command", "ses_1", "--", "title", "--json", "x"]);

        Assert.True(parsed.Json);
        Assert.Equal(["ses_1", "title", "Fix", "the", "bug"], parsed.Positionals);
        Assert.False(literal.Json);
        Assert.Equal(["ses_1", "title", "--json", "x"], literal.Positionals);
    }

    [Fact]
    public async Task The_stats_of_a_session_reach_the_terminal_with_their_line_ends()
    {
        using var h = new SessionHarness();
        h.Provider.Text("hello");
        using var session = h.NewSession();
        await session.RunAsync("hi", CancellationToken.None);
        string text = new SessionControl(h.Paths, h.Store).Stats(session.Id).ToText();

        Assert.Contains(Environment.NewLine, text);
        Assert.Equal(text, TerminalTextOf(text));
    }

    [Fact]
    public async Task A_database_from_a_newer_kc_is_a_message_and_an_exit_code_in_every_command()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var paths = Home(dir);
        using (new SqliteSessionStore(paths.Database))
        {
        }
        using (var connection = new SqliteConnection($"Data Source={paths.Database};Pooling=false"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO schema_version (version) VALUES (9999)";
            insert.ExecuteNonQuery();
        }

        foreach (var args in new[] { new[] { "sessions", "--all" }, ["status", "ses_none"], ["run", "--max-steps", "1"] })
        {
            var result = await KcProcess.RunWithInputAsync(profile, paths.Root, "go", args);

            Assert.Equal(1, result.Exit);
            Assert.Contains("newer kc", result.Error);
            Assert.DoesNotContain("Unhandled exception", result.Error);
        }
    }

    [Fact]
    public async Task A_session_title_with_escape_sequences_is_cleaned_in_the_session_list()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        var paths = Home(dir);
        using (var store = new SqliteSessionStore(paths.Database))
        {
            store.CreateSession(new SessionInfo { Id = "ses_evil", Folder = dir.Path, Title = "evil\u001b]52;c;ZXZpbA==\u0007 title" });
            store.SaveAgentSnapshot("ses_evil", new("abc", "build", "{}"));
            store.AppendMessage(new Message { SessionId = "ses_evil", Role = Role.User, AgentHash = "abc", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "hi" } } });
        }

        var result = await KcProcess.RunAsync(profile, paths.Root, "sessions", "--all");

        Assert.Equal(0, result.Exit);
        Assert.Contains("evil", result.Output);
        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain('\u0007', result.Output);
    }

    private static string TerminalTextOf(string text) => KitsuneCode.Cli.TerminalText.Clean(text);

    private static KitsunePaths Home(TempDir dir)
    {
        var paths = new KitsunePaths(dir.Combine("home"));
        Config.TestProviders.Bootstrap(paths);
        return paths;
    }
}
