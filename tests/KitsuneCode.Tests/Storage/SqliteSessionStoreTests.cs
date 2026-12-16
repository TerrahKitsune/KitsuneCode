using System.Text.Json;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Storage;

public class SqliteSessionStoreTests
{
    private static readonly ModelRef Local = new("local", "llama", "local");

    [Fact]
    public void Schema_version_is_recorded_once()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        new SqliteSessionStore(db).Dispose();
        new SqliteSessionStore(db).Dispose();
        using var connection = new SqliteConnection($"Data Source={db};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(version) FROM schema_version";
        Assert.Equal("1,2,3,4,5,6,7,8,9,10,11", command.ExecuteScalar());
    }

    [Fact]
    public void Unstarted_sessions_open_in_no_kc_are_deleted_at_startup_whatever_pid_they_record_and_open_or_used_ones_are_kept()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "abandoned", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "live", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "used", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "unclaimed", Folder = dir.Path });
        store.SaveAgentSnapshot("used", new("abc", "build", "{}"));
        store.AppendMessage(new Message { SessionId = "used", Role = Role.User, AgentHash = "abc", Model = Local, Parts = { new TextPart { Text = "hi" } } });

        // A recorded pid proves nothing (it may be reused by another program): the lock decides, and "abandoned" has the pid of this very process.
        SetLivePid(store, "abandoned", Environment.ProcessId);
        SetLivePid(store, "live", 2_000_000_000);
        foreach (var id in new[] { "abandoned", "live", "used", "unclaimed" })
        {
            Age(dir, id);
        }

        Assert.Equal(["abandoned", "unclaimed"], store.DeleteAbandonedSessions(id => id == "live").Order());
        Assert.Null(store.GetSession("abandoned"));
        Assert.NotNull(store.GetSession("live"));
        Assert.NotNull(store.GetSession("used"));
        Assert.Null(store.GetSession("unclaimed"));
        Assert.Empty(store.DeleteAbandonedSessions(id => id == "live"));
    }

    [Fact]
    public void A_session_that_was_created_a_moment_ago_is_left_to_whoever_is_creating_it_and_a_folder_note_does_not_keep_one_alive()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "new", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "noted", Folder = dir.Path });
        store.SaveAgentSnapshot("noted", new("abc", "build", "{}"));
        store.AppendMessage(new Message { SessionId = "noted", Role = Role.User, Synthetic = true, Source = "working folder", AgentHash = "abc", Model = Local, Parts = { new TextPart { Text = "Working folder changed." } } });
        Age(dir, "noted");

        Assert.Equal(["noted"], store.DeleteAbandonedSessions(_ => false));

        Assert.NotNull(store.GetSession("new"));
        Assert.Null(store.GetSession("noted"));
    }

    [Fact]
    public void A_database_from_a_newer_kc_is_refused_and_not_left_open()
    {
        using var dir = new TempDir();
        string path = dir.Combine("sessions.db");
        using (new SqliteSessionStore(path))
        {
        }
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=false"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO schema_version (version) VALUES (9999)";
            insert.ExecuteNonQuery();
        }

        var error = Assert.Throws<SessionDatabaseException>(() => new SqliteSessionStore(path));

        Assert.Contains("newer kc", error.Message);
        File.Delete(path); // the failed open released the file
    }

    [Fact]
    public void Deleting_a_session_removes_the_agent_snapshots_nothing_else_uses()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        foreach (var id in new[] { "a", "b" })
        {
            store.CreateSession(new SessionInfo { Id = id, Folder = dir.Path });
        }

        store.SaveAgentSnapshot("a", new("shared", "build", "{\"systemPrompt\":\"x\"}"));
        store.SaveAgentSnapshot("b", new("shared", "build", "{\"systemPrompt\":\"x\"}"));
        store.SaveAgentSnapshot("a", new("only-a", "plan", "{\"systemPrompt\":\"y\"}"));

        store.DeleteSession("a");
        Assert.Equal(["shared"], store.AgentSnapshots("b").Select(s => s.Hash));
        store.DeleteSession("b");

        using var connection = new SqliteConnection($"Data Source={dir.Combine("sessions.db")};Pooling=false");
        connection.Open();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM agent_snapshots";
        Assert.Equal(0L, count.ExecuteScalar());
    }

    [Fact]
    public void Moving_a_projects_sessions_leaves_the_unstarted_ones_alone()
    {
        using var dir = new TempDir();
        string target = dir.Combine("target");
        Directory.CreateDirectory(target);
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "started", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "unstarted", Folder = dir.Path });
        store.SaveAgentSnapshot("started", new("abc", "build", "{}"));
        store.AppendMessage(new Message { SessionId = "started", Role = Role.User, AgentHash = "abc", Model = Local, Parts = { new TextPart { Text = "hi" } } });

        Assert.Equal(1, store.MoveFolder(dir.Path, target));

        Assert.Equal(Folders.Normalize(target), store.GetSession("started")!.Folder);
        Assert.Equal(Folders.Normalize(dir.Path), store.GetSession("unstarted")!.Folder);
    }

    [Fact]
    public void Messages_parts_and_usage_round_trip()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s1", Folder = dir.Path, Title = "t", LastAgent = "build", LastModel = "local" });
        store.SaveAgentSnapshot("s1", new("abc", "build", "{}"));
        store.SaveAgentSnapshot("s1", new("abc", "build", "{}"));

        var user = new Message { SessionId = "s1", Role = Role.User, AgentHash = "abc", Model = Local, Parts = { new TextPart { Text = "hi" } } };
        store.AppendMessage(user);
        var reply = new Message { SessionId = "s1", Role = Role.Assistant, AgentHash = "abc", Model = Local, State = MessageState.Streaming };
        store.AppendMessage(reply);
        reply.Parts.Add(new ReasoningPart { Text = "think", Signature = "sig" });
        reply.Parts.Add(new TextPart { Text = "hello" });
        reply.Parts.Add(new ToolCallPart
        {
            CallId = "c1", Tool = "read", Input = JsonDocument.Parse("""{"filePath":"a.txt"}""").RootElement, Output = "1: x",
            Status = ToolStatus.Ok, Ms = 12, StartedAt = DateTimeOffset.UtcNow, Truncated = true, FullOutputPath = "C:/log/c1.txt",
        });
        reply.Parts.Add(new CompactionPart { Summary = "sum", Trigger = "auto", KeepFromSeq = 2 });
        reply.State = MessageState.Complete;
        reply.Finish = "tool_calls";
        store.UpdateMessage(reply);
        store.AddUsage(new UsageRecord { SessionId = "s1", MessageId = reply.Id, Model = Local, AgentHash = "abc", PromptTokens = 10, CachedTokens = 2, OutputTokens = 3, Finish = "tool_calls", DurationMs = 5, Timings = "{}" });

        var messages = store.Messages("s1");
        Assert.Equal([1, 2], messages.Select(m => m.Seq));
        var loaded = messages[1];
        Assert.Equal(MessageState.Complete, loaded.State);
        Assert.Equal("tool_calls", loaded.Finish);
        Assert.Equal("sig", Assert.IsType<ReasoningPart>(loaded.Parts[0]).Signature);
        Assert.Equal("hello", loaded.Text);
        var call = Assert.IsType<ToolCallPart>(loaded.Parts[2]);
        Assert.Equal("a.txt", call.Input.GetProperty("filePath").GetString());
        Assert.Equal((ToolStatus.Ok, 12L, true, "C:/log/c1.txt"), (call.Status, call.Ms!.Value, call.Truncated, call.FullOutputPath));
        Assert.Equal(2, Assert.IsType<CompactionPart>(loaded.Parts[3]).KeepFromSeq);
        Assert.Equal(10, Assert.Single(store.Usage("s1")).PromptTokens);
        Assert.Single(store.AgentSnapshots("s1"));

        var session = store.GetSession("s1")!;
        Assert.Equal(2, session.MessageCount);
        Assert.Equal("t", session.Title);
    }

    [Fact]
    public void Last_used_never_goes_backwards()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        var later = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var session = new SessionInfo { Id = "a", Folder = dir.Path, LastUsedAt = later };
        store.CreateSession(session);
        session.LastUsedAt = later.AddHours(-1); // a second process that opened the session earlier saves last
        store.UpdateSession(session);
        Assert.Equal(later, store.GetSession("a")!.LastUsedAt);
    }

    [Fact]
    public void Sessions_belong_to_their_folder_case_sensitively_on_linux()
    {
        OnlyOn.Linux();
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "a", Folder = dir.Path + "/Proj/" });
        store.AppendMessage(new Message { SessionId = "a", Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "x" } } });
        Assert.Equal(["a"], store.ListSessions(dir.Path + "/Proj").Select(s => s.Id));
        Assert.Empty(store.ListSessions(dir.Path + "/proj"));
    }

    [Fact]
    public void Sessions_belong_to_their_folder_case_insensitively()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "a", Folder = dir.Path + "\\Proj\\" });
        store.CreateSession(new SessionInfo { Id = "b", Folder = dir.Path + "\\other" });
        foreach (var id in new[] { "a", "b" })
        {
            store.AppendMessage(new Message { SessionId = id, Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Parts = { new TextPart { Text = "x" } } });
        }

        Assert.Equal(["a"], store.ListSessions((dir.Path + "\\PROJ").ToUpperInvariant()).Select(s => s.Id));
        Assert.Equal(2, store.ListProjects().Count);
        Assert.Equal(1, store.MoveFolder(dir.Path + "\\proj", dir.Path + "\\moved"));
        Assert.Equal(["a"], store.ListSessions(dir.Path + "\\moved").Select(s => s.Id));
        store.DeleteSession("a");
        Assert.Null(store.GetSession("a"));
    }

    [Fact]
    public void File_reads_are_kept_per_session_updated_in_place_and_deleted_with_the_session()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s", Folder = dir.Path });
        store.CreateSession(new SessionInfo { Id = "other", Folder = dir.Path });
        var first = new DateTime(2026, 11, 24, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567);
        store.SaveFileRead("s", "C:\a.txt", first);
        store.SaveFileRead("s", "C:\a.txt", first.AddMinutes(1));
        store.SaveFileRead("other", "C:\b.txt", first);

        Assert.Equal([("C:\a.txt", first.AddMinutes(1))], store.FileReads("s"));
        store.DeleteSession("s");
        Assert.Empty(store.FileReads("s"));
        Assert.Single(store.FileReads("other"));
    }

    [Fact]
    public void Release_clears_the_live_process_only_for_the_process_that_holds_it()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s", Folder = dir.Path });
        SetLivePid(store, "s", 1234);
        store.Release("s", 4321);
        Assert.Equal(1234, store.GetSession("s")!.LivePid);
        store.Release("s", 1234);
        Assert.Null(store.GetSession("s")!.LivePid);
    }

    /// <summary>Makes a session look two hours old, past the grace an abandoned-session sweep gives a new one.</summary>
    private static void Age(TempDir dir, string id)
    {
        using var connection = new SqliteConnection($"Data Source={dir.Combine("sessions.db")};Pooling=false");
        connection.Open();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE sessions SET created_at = $created WHERE id = $id";
        update.Parameters.AddWithValue("$created", KitsuneCode.Core.Timestamps.Utc(DateTimeOffset.UtcNow.AddHours(-2)));
        update.Parameters.AddWithValue("$id", id);
        update.ExecuteNonQuery();
    }

    private static void SetLivePid(SqliteSessionStore store, string id, int pid)
    {
        var session = store.GetSession(id)!;
        session.LivePid = pid;
        store.UpdateSession(session);
    }
}
