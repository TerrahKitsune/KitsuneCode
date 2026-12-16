using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Agent;

/// <summary>The goal as session state: saved on the session's row, and shown in its status.</summary>
public class GoalStateTests
{
    [Fact]
    public void A_goal_is_saved_with_the_session_and_removed_with_null()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        Assert.Null(session.Goal);

        session.SetGoal("all tests pass");

        Assert.Equal("all tests pass", session.Goal);
        Assert.Equal("all tests pass", h.Store.GetSession(session.Id)!.Goal);

        session.SetGoal(null);

        Assert.Null(session.Goal);
        Assert.Null(h.Store.GetSession(session.Id)!.Goal);
    }

    [Fact]
    public void A_goal_survives_reopening_the_database_and_shows_in_the_listing()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        using (var store = new SqliteSessionStore(db))
        {
            store.CreateSession(new SessionInfo { Id = "ses_1", Folder = dir.Path, Goal = "ship it" });
            store.CreateSession(new SessionInfo { Id = "ses_2", Folder = dir.Path });
            store.SaveAgentSnapshot("ses_1", new("abc", "build", "{}"));
            store.AppendMessage(new Message { SessionId = "ses_1", Role = Role.User, AgentHash = "abc", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "hi" } } });
        }

        using var reopened = new SqliteSessionStore(db);

        Assert.Equal("ship it", reopened.GetSession("ses_1")!.Goal);
        Assert.Null(reopened.GetSession("ses_2")!.Goal);
        Assert.Equal("ship it", reopened.ListSessions(null).Single(s => s.Id == "ses_1").Goal);
    }

    [Fact]
    public void A_database_from_before_the_goal_is_migrated_and_keeps_its_sessions_without_a_goal()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        using (var store = new SqliteSessionStore(db))
        {
            store.CreateSession(new SessionInfo { Id = "ses_old", Folder = dir.Path });
        }

        // Put the database back as migration 009 left it.
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE sessions DROP COLUMN schedule; ALTER TABLE sessions DROP COLUMN goal; DELETE FROM schema_version WHERE version IN (10, 11);";
            command.ExecuteNonQuery();
        }

        using var migrated = new SqliteSessionStore(db);
        var old = migrated.GetSession("ses_old")!;
        Assert.Null(old.Goal);

        old.Goal = "now with a goal";
        migrated.UpdateSession(old);

        Assert.Equal("now with a goal", migrated.GetSession("ses_old")!.Goal);
    }

    [Fact]
    public void The_status_carries_the_goal_in_json_and_without_one_says_null()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        session.SetGoal("all tests pass");

        var withGoal = SessionStatus.Of(session, running: false, waiting: null, pid: 1);
        var restored = SessionStatus.FromJson(withGoal.ToJson());
        session.SetGoal(null);
        var without = SessionStatus.Of(session, running: false, waiting: null, pid: 1).ToJson();

        Assert.Equal("all tests pass", withGoal.Goal);
        Assert.Equal("all tests pass", restored.Goal);
        Assert.True(without.ContainsKey("goal"));
        Assert.Null((string?)without["goal"]);
        Assert.Null(SessionStatus.FromJson(without).Goal);
    }

    [Fact]
    public void A_stored_status_has_the_goal_of_the_row()
    {
        var info = new SessionInfo { Id = "ses_1", Folder = "C:/work", Goal = "ship it" };

        Assert.Equal("ship it", SessionStatus.FromStore(info, 0, false, SessionStatus.NotLive).Goal);
    }
}
