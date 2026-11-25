using System.Diagnostics;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Storage;

/// <summary>Deleting sessions, and what is left of one that could not be deleted completely.</summary>
public class SessionDeletionTests
{
    [Fact]
    public void A_snapshot_whose_session_link_fails_is_not_left_behind_for_a_sweep_to_trip_over()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        using var store = new SqliteSessionStore(db);

        Assert.ThrowsAny<SqliteException>(() => store.SaveAgentSnapshot("no_such_session", new("orphan", "build", "{}")));

        using var connection = new SqliteConnection($"Data Source={db};Pooling=false");
        connection.Open();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM agent_snapshots WHERE hash = 'orphan'";
        Assert.Equal(0L, count.ExecuteScalar());
    }

    [Fact]
    public void A_log_folder_that_cannot_be_removed_is_reported_and_one_that_is_not_there_is_not()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine("config"));
        Assert.True(paths.DeleteSessionLogs("never_had_logs"));
        Directory.CreateDirectory(paths.SessionLogDir("s1"));
        using var inUse = new FileStream(Path.Combine(paths.SessionLogDir("s1"), "session.log"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.False(paths.DeleteSessionLogs("s1"));
    }

    [Fact]
    public void Deleting_a_session_whose_log_folder_stays_says_so_after_the_row_is_gone()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine("config"));
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s1", Folder = dir.Path });
        Directory.CreateDirectory(paths.SessionLogDir("s1"));
        using var inUse = new FileStream(Path.Combine(paths.SessionLogDir("s1"), "output.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var error = Assert.Throws<IOException>(() => new SessionAdmin(paths, store).Delete("s1"));

        Assert.Contains("log folder", error.Message);
        Assert.Null(store.GetSession("s1"));
    }

    [Fact]
    public void The_startup_sweep_removes_the_log_folders_of_the_sessions_it_deletes()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        var paths = new KitsunePaths(dir.Combine("config"));
        using var store = new SqliteSessionStore(db);
        store.CreateSession(new SessionInfo { Id = "abandoned", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "open", Folder = dir.Path });
        foreach (var id in new[] { "abandoned", "open" })
        {
            Directory.CreateDirectory(paths.SessionLogDir(id));
            File.WriteAllText(Path.Combine(paths.SessionLogDir(id), "session.log"), "x");
        }
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            connection.Open();
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE sessions SET created_at = '2000-01-01T00:00:00.000Z'";
            age.ExecuteNonQuery();
        }
        using var held = SessionLock.TryAcquire(paths.SessionLogDir("open"));

        int swept = new SessionAdmin(paths, store).DeleteAbandoned();

        Assert.Equal(1, swept);
        Assert.False(Directory.Exists(paths.SessionLogDir("abandoned")));
        Assert.True(Directory.Exists(paths.SessionLogDir("open")));
        Assert.NotNull(store.GetSession("open"));
    }

    [Fact]
    public void A_probe_that_may_not_sleep_answers_at_once_for_a_held_lock()
    {
        using var dir = new TempDir();
        using var held = SessionLock.TryAcquire(dir.Path);
        Assert.NotNull(held);

        var patient = Stopwatch.StartNew();
        Assert.True(SessionLock.IsHeld(dir.Path));
        patient.Stop();
        var quick = Stopwatch.StartNew();
        Assert.True(SessionLock.IsHeld(dir.Path, retry: false));
        quick.Stop();

        Assert.True(quick.Elapsed < patient.Elapsed, $"{quick.Elapsed} against {patient.Elapsed}");
    }
}
