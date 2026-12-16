using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Tests.Storage;

/// <summary>Messages tagged with a sub-agent run (<c>subagent_id</c>) stay out of every query for the session's own view.</summary>
public class SubagentStorageTests
{
    private static readonly ModelRef Local = new("local", "llama", "local");

    [Fact]
    public void Messages_are_the_sessions_own_unless_the_sub_agent_runs_are_asked_for()
    {
        using var dir = new TempDir();
        using var store = Seeded(dir);

        Assert.Equal(["the prompt", "calls subagent", "the answer"], store.Messages("s").Select(m => m.Text));
        var all = store.Messages("s", subagents: true);
        Assert.Equal(7, all.Count);
        Assert.Equal([null, null, "call-1#1", "call-1#2", "call-1#1", "call-1#2", null], all.Select(m => m.SubagentId));
        Assert.Equal(all.Select(m => m.Seq).Order(), all.Select(m => m.Seq)); // time order
    }

    [Fact]
    public void A_read_from_a_message_on_gets_that_message_and_what_follows_and_nothing_before_it()
    {
        using var dir = new TempDir();
        using var store = Seeded(dir);
        var all = store.Messages("s", subagents: true);
        var own = all.Where(m => m.SubagentId is null).ToList();

        Assert.Equal(own[^1].Seq, store.SeqOfLast("s", 1));
        Assert.Equal(own[0].Seq, store.SeqOfLast("s", 3));
        Assert.Null(store.SeqOfLast("s", 4));
        Assert.Null(store.SeqOfLast("s", 0));
        Assert.Equal(own[1].Seq, store.SeqOf("s", own[1].Id));
        Assert.Null(store.SeqOf("s", all.First(m => m.SubagentId is not null).Id)); // a sub-agent's message is not the session's own
        Assert.Null(store.SeqOf("s", "no such message"));
        Assert.Equal(all.Skip(1).Select(m => m.Id), store.Messages("s", subagents: true, fromSeq: own[1].Seq).Select(m => m.Id));
        Assert.Equal(["calls subagent", "the answer"], store.Messages("s", fromSeq: own[1].Seq).Select(m => m.Text));
    }

    [Fact]
    public void Counts_size_and_prompt_history_leave_the_sub_agent_runs_out()
    {
        using var dir = new TempDir();
        using var store = Seeded(dir);

        var session = store.GetSession("s")!;
        Assert.Equal(3, session.MessageCount);
        var listed = Assert.Single(store.ListSessions(null));
        Assert.Equal(3, listed.MessageCount);
        Assert.Equal("the prompt".Length + "calls subagent".Length + "the answer".Length, listed.Size);
        Assert.Equal(0, session.Size); // a lookup does not add the text up
        Assert.Equal(["the prompt"], store.UserPrompts(dir.Path, 10));
    }

    [Fact]
    public void Deleting_from_a_message_on_takes_the_sub_agent_runs_after_it_too()
    {
        using var dir = new TempDir();
        using var store = Seeded(dir);

        store.DeleteMessagesFrom("s", 2);

        Assert.Equal(["the prompt"], store.Messages("s").Select(m => m.Text));
        Assert.Single(store.Messages("s", subagents: true));
    }

    [Fact]
    public void A_database_from_before_the_column_gets_it_and_keeps_its_messages_as_the_sessions_own()
    {
        using var dir = new TempDir();
        string db = dir.Combine("sessions.db");
        using (var first = new SqliteSessionStore(db))
        {
            first.CreateSession(new SessionInfo { Id = "old", Folder = dir.Path });
            first.AppendMessage(Msg("old", Role.User, "from version 8"));
        }
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE sessions DROP COLUMN schedule; ALTER TABLE sessions DROP COLUMN goal; ALTER TABLE messages DROP COLUMN subagent_id; DELETE FROM schema_version WHERE version IN (9, 10, 11)";
            command.ExecuteNonQuery();
        }

        using var reopened = new SqliteSessionStore(db);
        var message = Assert.Single(reopened.Messages("old"));
        Assert.Equal("from version 8", message.Text);
        Assert.Null(message.SubagentId);
        reopened.AppendMessage(Msg("old", Role.Assistant, "sub", "c#1"));
        Assert.Single(reopened.Messages("old"));
        Assert.Equal(2, reopened.Messages("old", subagents: true).Count);
    }

    private static Message Msg(string session, Role role, string text, string? subagent = null, bool synthetic = false) => new()
    {
        SessionId = session, Role = role, AgentHash = "a", Model = Local, SubagentId = subagent, Synthetic = synthetic, Parts = { new TextPart { Text = text } },
    };

    /// <summary>A session with its own prompt and answer and, between them, a sub-agent run of two tasks.</summary>
    private static SqliteSessionStore Seeded(TempDir dir)
    {
        var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s", Folder = dir.Path });
        store.AppendMessage(Msg("s", Role.User, "the prompt"));
        store.AppendMessage(Msg("s", Role.Assistant, "calls subagent"));
        store.AppendMessage(Msg("s", Role.User, "task one prompt", "call-1#1"));
        store.AppendMessage(Msg("s", Role.User, "task two prompt", "call-1#2"));
        store.AppendMessage(Msg("s", Role.Assistant, "task one answer", "call-1#1"));
        store.AppendMessage(Msg("s", Role.Assistant, "task two answer", "call-1#2"));
        store.AppendMessage(Msg("s", Role.Assistant, "the answer"));
        return store;
    }
}
