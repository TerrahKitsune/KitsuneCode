using System.Diagnostics.CodeAnalysis;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Agent;

public class TitleTests
{
    [Fact]
    public async Task Generated_titles_name_the_session_after_the_first_answer()
    {
        using var h = Generated();
        h.Provider.Text("Foxes are canids.").Text("\"Fox Facts.\"\nignored");
        using var session = h.NewSession();
        await session.RunAsync("Tell me about foxes in detail please", CancellationToken.None);
        await session.TitleTask;

        Assert.Equal("Fox Facts", session.Info.Title);
        Assert.Equal("Fox Facts", h.Store.GetSession(session.Id)!.Title);
    }

    [Fact]
    public async Task A_session_with_a_generated_title_can_be_disposed_twice()
    {
        using var h = Generated();
        h.Provider.Text("Foxes are canids.").Text("Fox Facts");
        using var session = h.NewSession();
        await session.RunAsync("Tell me about foxes in detail please", CancellationToken.None);
        await session.TitleTask;

        session.Dispose();
        session.Dispose();
    }

    [Fact]
    public async Task The_title_call_is_recorded_and_marked_but_not_part_of_the_conversation()
    {
        using var h = Generated();
        h.Provider.Text("Foxes are canids.").Text("Fox Facts").Text("More about foxes.");
        using var session = h.NewSession();
        await session.RunAsync("foxes?", CancellationToken.None);
        await session.TitleTask;
        await session.RunAsync("and more?", CancellationToken.None);

        Assert.Equal(3, h.Provider.Requests.Count);
        Assert.Empty(h.Provider.Requests[1].Tools);
        Assert.Contains("Summarise this conversation", h.Provider.Requests[1].Messages.Single().Text);
        Assert.DoesNotContain(h.Provider.Requests[2].Messages, m => m.Text.Contains("Summarise this conversation"));
        Assert.Equal(2, h.Store.Messages(session.Id).Count(m => m.Role == Role.User));

        var call = Assert.Single(h.Store.Usage(session.Id), u => u.Purpose == AgentSession.TitlePurpose);
        Assert.Null(call.MessageId);
        var exported = SessionExporter.Export(h.Store, session.Id);
        Assert.Equal("title", exported["auxiliaryCalls"]![0]!["purpose"]!.GetValue<string>());
    }

    [Fact]
    public async Task Headless_never_makes_the_title_call_and_neither_does_first_prompt_mode()
    {
        using (var headless = Generated(interactive: false))
        {
            headless.Provider.Text("answer");
            using var session = headless.NewSession();
            await session.RunAsync("hi", CancellationToken.None);
            await session.TitleTask;
            Assert.Single(headless.Provider.Requests);
            Assert.Equal("hi", session.Info.Title);
        }
        using var plain = new SessionHarness { GenerateTitles = true };
        plain.Provider.Text("answer");
        using var second = plain.NewSession();
        await second.RunAsync("hi", CancellationToken.None);
        await second.TitleTask;
        Assert.Single(plain.Provider.Requests);
    }

    [Fact]
    public async Task A_failed_title_call_keeps_the_first_prompt_title()
    {
        using var h = Generated();
        h.Provider.Text("answer").Fail(new ProviderException(ProviderErrorKind.Server, "boom"));
        using var session = h.NewSession();
        await session.RunAsync("my question", CancellationToken.None);
        await session.TitleTask;

        Assert.Equal("my question", session.Info.Title);
        Assert.DoesNotContain(h.Store.Usage(session.Id), u => u.Purpose == AgentSession.TitlePurpose);
        Assert.Equal(2, h.Provider.Requests.Count);
    }

    [Fact]
    public async Task A_title_the_user_set_is_not_overwritten()
    {
        using var h = Generated();
        h.Provider.Text("answer").Text("Generated Title");
        using var session = h.NewSession();
        session.Info.Title = "mine";
        h.Store.UpdateSession(session.Info);
        await session.RunAsync("my question", CancellationToken.None);
        await session.TitleTask;

        Assert.Equal("mine", session.Info.Title);
        Assert.Equal("mine", h.Store.GetSession(session.Id)!.Title);
    }

    [Fact]
    public async Task The_title_model_is_used_when_configured()
    {
        using var h = Generated(extra: "\"titleModel\": \"llama/other\", ");
        h.Provider.Text("answer").Text("Other Model Title");
        using var session = h.NewSession();
        await session.RunAsync("hello", CancellationToken.None);
        await session.TitleTask;

        Assert.Equal("llama/other", h.Provider.Requests[1].Model.Name);
        Assert.Equal("llama/local", h.Provider.Requests[0].Model.Name);
        Assert.Equal("Other Model Title", session.Info.Title);
    }

    [Fact]
    public void An_unknown_title_model_is_a_config_error()
    {
        using var h = new SessionHarness(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace(
            "\"defaults\":", "\"titleModel\": \"nope\", \"defaults\":")));
        var error = Assert.Throws<ConfigException>(() => h.Services());
        Assert.Contains("titleModel", error.Message);
    }

    [Fact]
    public void An_empty_unnamed_session_is_never_listed_and_is_removed_when_closed()
    {
        using var h = new SessionHarness();
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            Assert.Empty(h.Store.ListSessions(h.Folder));
            Assert.Empty(h.Store.ListProjects());
        }
        Assert.Null(h.Store.GetSession(id));
    }

    [Fact]
    public async Task A_session_with_messages_is_kept_and_a_title_alone_does_not_keep_one()
    {
        using var h = new SessionHarness();
        h.Provider.Text("answer");
        string written, titled;
        using (var session = h.NewSession())
        {
            written = session.Id;
            await session.RunAsync("hi", CancellationToken.None);
        }
        using (var session = h.NewSession())
        {
            titled = session.Id;
            session.Info.Title = "named but empty";
            h.Store.UpdateSession(session.Info);
            Assert.DoesNotContain(h.Store.ListSessions(h.Folder), s => s.Id == titled);
        }
        Assert.Equal([written], h.Store.ListSessions(h.Folder).Select(s => s.Id));
        Assert.Null(h.Store.GetSession(titled));
        Assert.Single(h.Store.ListProjects());
    }

    [Fact]
    public void Opening_the_store_once_removes_all_sessions_without_messages_and_nothing_else()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        new SqliteSessionStore(db).Dispose();
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            connection.Open();
            [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "The test's own constant SQL.")]
            void Run(string sql)
            {
                using var c = connection.CreateCommand();
                c.CommandText = sql;
                c.ExecuteNonQuery();
            }
            Run("ALTER TABLE usage DROP COLUMN purpose");
            Run("ALTER TABLE sessions DROP COLUMN started");
            Run("ALTER TABLE messages DROP COLUMN subagent_id");
            Run("ALTER TABLE messages DROP COLUMN source");
            Run("DROP TABLE file_reads");
            Run("DROP INDEX sessions_parent");
            Run("ALTER TABLE sessions DROP COLUMN parent_id");
            Run("ALTER TABLE sessions DROP COLUMN schedule");
            Run("ALTER TABLE sessions DROP COLUMN goal");
            Run("DELETE FROM schema_version WHERE version IN (2, 3, 4, 5, 6, 7, 8, 9, 10, 11)");
            string Row(string id, string title) => $"INSERT INTO sessions (id, folder, folder_key, title, created_at, last_used_at) VALUES ('{id}', 'C:\\f', 'c:\\f', '{title}', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')";
            Run(Row("empty", string.Empty));
            Run(Row("named", "mine"));
            Run(Row("written", string.Empty));
            Run(Row("notes", string.Empty));
            Run("INSERT INTO messages (id, session_id, seq, role, agent_hash, model_name, provider, model_id, created_at, state, synthetic) VALUES ('n1', 'notes', 1, 'user', 'a', 'local', 'llama', 'local', '2026-01-01T00:00:00Z', 'complete', 1)");
            Run("INSERT INTO messages (id, session_id, seq, role, agent_hash, model_name, provider, model_id, created_at, state) VALUES ('m1', 'written', 1, 'user', 'a', 'local', 'llama', 'local', '2026-01-01T00:00:00Z', 'complete')");
        }
        using var reopened = new SqliteSessionStore(db);
        Assert.Null(reopened.GetSession("empty"));
        Assert.Null(reopened.GetSession("notes"));
        Assert.Null(reopened.GetSession("named"));
        Assert.NotNull(reopened.GetSession("written"));
    }

    [Fact]
    public async Task A_closed_session_does_not_write_its_live_pid_back_to_the_store()
    {
        using var h = Generated();
        h.Provider.Text("Foxes are canids.").Text("Fox Facts");
        var session = h.NewSession();
        await session.RunAsync("Tell me about foxes in detail please", CancellationToken.None);
        await session.TitleTask;
        string id = session.Id;

        session.Dispose();
        h.Store.UpdateSession(session.Info);

        Assert.Null(h.Store.GetSession(id)!.LivePid);
    }

    private static SessionHarness Generated(bool interactive = true, string extra = "")
    {
        var h = new SessionHarness(paths =>
        {
            File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"defaults\":", $"\"titles\": \"generated\", {extra}\"defaults\":"));
            SessionHarness.AddModel(paths, "other", """{ "id": "other" }""");
        });
        h.GenerateTitles = interactive;
        return h;
    }
}
