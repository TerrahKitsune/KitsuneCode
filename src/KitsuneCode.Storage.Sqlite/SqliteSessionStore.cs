using System.Diagnostics.CodeAnalysis;
using KitsuneCode.Core;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Storage.Sqlite;

/// <summary>The session store on SQLite. One connection, used under a lock; WAL so other <c>kc</c> processes can read.</summary>
public sealed class SqliteSessionStore : ISessionStore
{
    private const string TextSize = "(SELECT coalesce(sum(length(p.text)), 0) FROM parts p JOIN messages m ON m.id = p.message_id WHERE m.session_id = s.id AND m.subagent_id IS NULL)";

    /// <summary>A session without its text size: adding that up reads every part of the session, which a lookup has no use for.</summary>
    private const string SessionColumns = $"""
        s.id, s.folder, s.title, s.created_at, s.last_used_at, s.last_agent, s.last_model, s.effort, s.live_pid,
        (SELECT count(*) FROM messages m WHERE m.session_id = s.id AND m.subagent_id IS NULL),
        0,
        s.started, s.parent_id, s.goal, s.schedule
        """;

    private const string SessionColumnsWithSize = $"""
        s.id, s.folder, s.title, s.created_at, s.last_used_at, s.last_agent, s.last_model, s.effort, s.live_pid,
        (SELECT count(*) FROM messages m WHERE m.session_id = s.id AND m.subagent_id IS NULL),
        {TextSize},
        s.started, s.parent_id, s.goal, s.schedule
        """;

    /// <summary>A session in which no message was ever sent is never listed (it is removed when closed, and once by migration 003); /clear keeps a session started.</summary>
    private const string Kept = "s.started = 1";

    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

    public SqliteSessionStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _db.Open();
            Exec("PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
            SchemaMigrator.Migrate(_db);
        }
        catch
        {
            _db.Dispose(); // a store that can't be opened must not keep the file open
            throw;
        }
    }

    public void Dispose() => _db.Dispose();

    // ---- sessions
    public void CreateSession(SessionInfo session)
    {
        lock (_gate)
        {
            Exec(
                """
                INSERT INTO sessions (id, folder, folder_key, title, created_at, last_used_at, last_agent, last_model, effort, live_pid, parent_id, goal, schedule)
                VALUES ($id, $folder, $key, $title, $created, $used, $agent, $model, $effort, $pid, $parent, $goal, $schedule)
                """,
                SessionParameters(session));
        }
    }

    public void UpdateSession(SessionInfo session)
    {
        lock (_gate)
        {
            Exec(
                """
                UPDATE sessions SET folder = $folder, folder_key = $key, title = $title, last_used_at = max(last_used_at, $used),
                    last_agent = $agent, last_model = $model, effort = $effort, live_pid = $pid, parent_id = $parent, goal = $goal, schedule = $schedule
                WHERE id = $id
                """,
                SessionParameters(session));
        }
    }

    public SessionInfo? GetSession(string id)
    {
        lock (_gate)
        {
            return Query($"SELECT {SessionColumns} FROM sessions s WHERE s.id = $id", ReadSession, ("$id", id)).FirstOrDefault();
        }
    }

    public IReadOnlyList<SessionInfo> ListSessions(string? folder)
    {
        lock (_gate)
        {
            return folder is null
                ? Query($"SELECT {SessionColumnsWithSize} FROM sessions s WHERE {Kept} ORDER BY s.last_used_at DESC", ReadSession)
                : Query($"SELECT {SessionColumnsWithSize} FROM sessions s WHERE {Kept} AND s.folder_key = $key ORDER BY s.last_used_at DESC", ReadSession, ("$key", Folders.Key(folder)));
        }
    }

    public IReadOnlyList<SessionInfo> ListRecordedLive(string? folder)
    {
        lock (_gate)
        {
            return folder is null
                ? Query($"SELECT {SessionColumns} FROM sessions s WHERE s.live_pid IS NOT NULL ORDER BY s.last_used_at DESC", ReadSession)
                : Query(
                    $"SELECT {SessionColumns} FROM sessions s WHERE s.live_pid IS NOT NULL AND s.folder_key = $key ORDER BY s.last_used_at DESC",
                    ReadSession,
                    ("$key", Folders.Key(folder)));
        }
    }

    public IReadOnlyList<SessionInfo> Children(string parentId)
    {
        lock (_gate)
        {
            return Query($"SELECT {SessionColumns} FROM sessions s WHERE s.parent_id = $p ORDER BY s.created_at", ReadSession, ("$p", parentId));
        }
    }

    public void DeleteSession(string id)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            Exec("DELETE FROM sessions WHERE id = $id", ("$id", id));

            // The agent snapshots hold full system prompts; one that no session uses any more goes too.
            Exec("DELETE FROM agent_snapshots WHERE hash NOT IN (SELECT hash FROM session_agents)");
            tx.Commit();
        }
    }

    public IReadOnlyList<string> UserPrompts(string folder, int limit)
    {
        lock (_gate)
        {
            return Query(
                """
                SELECT p.text FROM messages m
                JOIN sessions s ON s.id = m.session_id
                JOIN parts p ON p.message_id = m.id AND p.kind = 'text'
                WHERE s.folder_key = $key AND m.role = 'user' AND m.synthetic = 0 AND m.subagent_id IS NULL
                ORDER BY m.created_at DESC, m.seq DESC LIMIT $limit
                """,
                r => r.GetString(0),
                ("$key", Folders.Key(folder)),
                ("$limit", limit));
        }
    }

    public IReadOnlyList<ProjectInfo> ListProjects()
    {
        lock (_gate)
        {
            return Query(
                $"""
                SELECT (SELECT s2.folder FROM sessions s2 WHERE s2.folder_key = s.folder_key ORDER BY s2.last_used_at DESC LIMIT 1),
                       count(*), max(s.last_used_at)
                FROM sessions s WHERE {Kept} GROUP BY s.folder_key ORDER BY max(s.last_used_at) DESC
                """,
                r => new ProjectInfo(r.GetString(0), r.GetInt32(1), Timestamps.ParseUtc(r.GetString(2))));
        }
    }

    public int MoveFolder(string oldFolder, string newFolder)
    {
        lock (_gate)
        {
            // Only started sessions: an unstarted one may be open in a kc whose lock nobody checked.
            return Exec(
                "UPDATE sessions SET folder = $folder, folder_key = $key WHERE folder_key = $old AND started = 1",
                ("$folder", Folders.Normalize(newFolder)),
                ("$key", Folders.Key(newFolder)),
                ("$old", Folders.Key(oldFolder)));
        }
    }

    public IReadOnlyList<string> DeleteAbandonedSessions(Func<string, bool> isOpen)
    {
        lock (_gate)
        {
            // Never started (the flag is the truth: a note about the folder is a message too) and open in no kc: the session lock says so, as a pid may
            // belong to another program by now.
            // An hour's grace keeps a session that another kc is just creating.
            string cutoff = Timestamps.Utc(DateTimeOffset.UtcNow - TimeSpan.FromHours(1));
            var abandoned = Query("SELECT s.id FROM sessions s WHERE s.started = 0 AND s.created_at < $cutoff", r => r.GetString(0), ("$cutoff", cutoff)).Where(id => !isOpen(id)).ToList();
            foreach (var id in abandoned)
            {
                Exec("DELETE FROM sessions WHERE id = $id", ("$id", id));
            }

            return abandoned;
        }
    }

    public void SaveFileRead(string sessionId, string path, DateTime lastWriteUtc)
    {
        lock (_gate)
        {
            Exec(
                "INSERT INTO file_reads (session_id, path, mtime_ticks) VALUES ($s, $p, $t) ON CONFLICT (session_id, path) DO UPDATE SET mtime_ticks = $t",
                ("$s", sessionId),
                ("$p", path),
                ("$t", lastWriteUtc.Ticks));
        }
    }

    public IReadOnlyList<(string Path, DateTime LastWriteUtc)> FileReads(string sessionId)
    {
        lock (_gate)
        {
            return Query(
                "SELECT path, mtime_ticks FROM file_reads WHERE session_id = $s",
                r => (r.GetString(0), new DateTime(r.GetInt64(1), DateTimeKind.Utc)),
                ("$s", sessionId));
        }
    }

    public void Release(string sessionId, int pid)
    {
        lock (_gate)
        {
            Exec("UPDATE sessions SET live_pid = NULL WHERE id = $id AND live_pid = $pid", ("$id", sessionId), ("$pid", pid));
        }
    }

    // ---- agent snapshots
    public void SaveAgentSnapshot(string sessionId, AgentSnapshot snapshot)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            Exec(
                "INSERT OR IGNORE INTO agent_snapshots (hash, name, json) VALUES ($hash, $name, $json)",
                ("$hash", snapshot.Hash),
                ("$name", snapshot.Name),
                ("$json", snapshot.Json));
            Exec("INSERT OR IGNORE INTO session_agents (session_id, hash) VALUES ($s, $hash)", ("$s", sessionId), ("$hash", snapshot.Hash));
            tx.Commit();
        }
    }

    public IReadOnlyList<AgentSnapshot> AgentSnapshots(string sessionId)
    {
        lock (_gate)
        {
            return Query(
                """
                SELECT a.hash, a.name, a.json FROM agent_snapshots a JOIN session_agents sa ON sa.hash = a.hash
                WHERE sa.session_id = $s ORDER BY a.name, a.hash
                """,
                r => new AgentSnapshot(r.GetString(0), r.GetString(1), r.GetString(2)),
                ("$s", sessionId));
        }
    }

    // ---- messages
    public void AppendMessage(Message message)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            message.Seq = Query("SELECT coalesce(max(seq), 0) + 1 FROM messages WHERE session_id = $s", r => r.GetInt32(0), ("$s", message.SessionId))[0];
            Exec(
                """
                INSERT INTO messages (id, session_id, seq, role, agent_hash, model_name, provider, model_id, created_at, completed_at, state, synthetic, source, subagent_id, finish, error)
                VALUES ($id, $s, $seq, $role, $agent, $mname, $provider, $mid, $created, $completed, $state, $synthetic, $source, $sub, $finish, $error)
                """,
                MessageParameters(message));
            WriteParts(message);
            Exec(
                "UPDATE sessions SET last_used_at = $now, started = max(started, $real) WHERE id = $s",
                ("$now", Timestamps.Utc(DateTimeOffset.UtcNow)),
                ("$real", message.Synthetic ? 0 : 1),
                ("$s", message.SessionId));
            tx.Commit();
        }
    }

    public void DeleteMessagesFrom(string sessionId, int fromSeq)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            if (fromSeq <= 1)
            {
                Exec("DELETE FROM usage WHERE session_id = $s", ("$s", sessionId));
            }
            else
            {
                Exec("DELETE FROM usage WHERE session_id = $s AND message_id IN (SELECT id FROM messages WHERE session_id = $s AND seq >= $seq)", ("$s", sessionId), ("$seq", fromSeq));
            }

            Exec("DELETE FROM messages WHERE session_id = $s AND seq >= $seq", ("$s", sessionId), ("$seq", fromSeq));
            tx.Commit();
        }
    }

    public void UpdateMessage(Message message)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction(deferred: false);
            Exec(
                """
                UPDATE messages SET agent_hash = $agent, model_name = $mname, provider = $provider, model_id = $mid,
                    completed_at = $completed, state = $state, finish = $finish, error = $error
                WHERE id = $id
                """,
                MessageParameters(message));
            Exec("DELETE FROM parts WHERE message_id = $id", ("$id", message.Id));
            WriteParts(message);
            tx.Commit();
        }
    }

    public (string Id, int Seq)? LastMessage(string sessionId)
    {
        lock (_gate)
        {
            var last = Query(
                "SELECT id, seq FROM messages WHERE session_id = $s AND subagent_id IS NULL ORDER BY seq DESC LIMIT 1",
                r => (r.GetString(0), r.GetInt32(1)),
                ("$s", sessionId));
            return last.Count == 0 ? null : last[0];
        }
    }

    public int? SeqOf(string sessionId, string messageId)
    {
        lock (_gate)
        {
            return Query(
                "SELECT seq FROM messages WHERE session_id = $s AND id = $id AND subagent_id IS NULL",
                r => (int?)r.GetInt32(0),
                ("$s", sessionId),
                ("$id", messageId)).FirstOrDefault();
        }
    }

    public int? SeqOfLast(string sessionId, int count)
    {
        if (count < 1)
        {
            return null;
        }

        lock (_gate)
        {
            return Query(
                "SELECT seq FROM messages WHERE session_id = $s AND subagent_id IS NULL ORDER BY seq DESC LIMIT 1 OFFSET $skip",
                r => (int?)r.GetInt32(0),
                ("$s", sessionId),
                ("$skip", count - 1)).FirstOrDefault();
        }
    }

    public IReadOnlyList<Message> Messages(string sessionId, bool subagents = false, int fromSeq = 0)
    {
        lock (_gate)
        {
            // The session's own view leaves out the sub-agent runs' messages.
            int all = subagents ? 1 : 0;
            var messages = Query(
                """
                SELECT id, seq, role, agent_hash, model_name, provider, model_id, created_at, completed_at, state, synthetic, finish, error, source, subagent_id
                FROM messages WHERE session_id = $s AND seq >= $from AND ($all = 1 OR subagent_id IS NULL) ORDER BY seq
                """,
                r => new Message
            {
                Id = r.GetString(0),
                SessionId = sessionId,
                Seq = r.GetInt32(1),
                Role = r.GetString(2) == "user" ? Role.User : Role.Assistant,
                AgentHash = r.GetString(3),
                Model = new ModelRef(r.GetString(4), r.GetString(5), r.GetString(6)),
                CreatedAt = Timestamps.ParseUtc(r.GetString(7)),
                CompletedAt = r.IsDBNull(8) ? null : Timestamps.ParseUtc(r.GetString(8)),
                State = Enum.Parse<MessageState>(r.GetString(9), ignoreCase: true),
                Synthetic = r.GetInt32(10) != 0,
                Finish = Str(r, 11),
                Error = Str(r, 12),
                Source = Str(r, 13),
                SubagentId = Str(r, 14),
            },
                ("$s", sessionId),
                ("$from", fromSeq),
                ("$all", all));

            // Another process may append between this statement and the one before: the parts of a message the first one didn't see are not ours to read.
            var byId = messages.ToDictionary(m => m.Id);
            foreach (var (messageId, part) in Query(
                """
                SELECT p.message_id, p.id, p.kind, p.text, p.data FROM parts p JOIN messages m ON m.id = p.message_id
                WHERE m.session_id = $s AND m.seq >= $from AND ($all = 1 OR m.subagent_id IS NULL) ORDER BY m.seq, p.seq
                """,
                r => (r.GetString(0), PartCodec.Decode(r.GetString(1), r.GetString(2), r.GetString(3), Str(r, 4))),
                ("$s", sessionId),
                ("$from", fromSeq),
                ("$all", all)))
                if (byId.TryGetValue(messageId, out var owner))
                {
                    owner.Parts.Add(part);
                }

            return messages;
        }
    }

    // ---- usage
    public void AddUsage(UsageRecord usage)
    {
        lock (_gate)
        {
            Exec(
                """
                INSERT INTO usage (session_id, message_id, model_name, provider, model_id, agent_hash, prompt_tokens, cached_tokens,
                    output_tokens, reasoning_tokens, cache_write_tokens, finish, duration_ms, ttft_ms, timings, created_at, purpose)
                VALUES ($s, $m, $mname, $provider, $mid, $agent, $prompt, $cached, $output, $reasoning, $cachew, $finish, $ms, $ttft, $timings, $created, $purpose)
                """,
                ("$s", usage.SessionId),
                ("$m", usage.MessageId),
                ("$mname", usage.Model.Name),
                ("$provider", usage.Model.Provider),
                ("$mid", usage.Model.Id),
                ("$agent", usage.AgentHash),
                ("$prompt", usage.PromptTokens),
                ("$cached", usage.CachedTokens),
                ("$output", usage.OutputTokens),
                ("$reasoning", usage.ReasoningTokens),
                ("$cachew", usage.CacheWriteTokens),
                ("$finish", usage.Finish),
                ("$ms", usage.DurationMs),
                ("$ttft", usage.TimeToFirstTokenMs),
                ("$timings", usage.Timings),
                ("$created", Timestamps.Utc(usage.CreatedAt)),
                ("$purpose", usage.Purpose));
        }
    }

    public IReadOnlyList<UsageRecord> Usage(string sessionId)
    {
        lock (_gate)
        {
            return Query(
                """
                SELECT message_id, model_name, provider, model_id, agent_hash, prompt_tokens, cached_tokens, output_tokens,
                    reasoning_tokens, cache_write_tokens, finish, duration_ms, ttft_ms, timings, created_at, purpose
                FROM usage WHERE session_id = $s ORDER BY id
                """,
                r => new UsageRecord
            {
                SessionId = sessionId,
                MessageId = Str(r, 0),
                Model = new ModelRef(r.GetString(1), r.GetString(2), r.GetString(3)),
                AgentHash = r.GetString(4),
                PromptTokens = r.GetInt64(5),
                CachedTokens = r.GetInt64(6),
                OutputTokens = r.GetInt64(7),
                ReasoningTokens = r.IsDBNull(8) ? null : r.GetInt64(8),
                CacheWriteTokens = r.IsDBNull(9) ? null : r.GetInt64(9),
                Finish = r.GetString(10),
                DurationMs = r.GetInt64(11),
                TimeToFirstTokenMs = r.IsDBNull(12) ? null : r.GetInt64(12),
                Timings = Str(r, 13),
                CreatedAt = Timestamps.ParseUtc(r.GetString(14)),
                Purpose = r.GetString(15),
            },
                ("$s", sessionId));
        }
    }

    private static (string, object?)[] SessionParameters(SessionInfo s) =>
    [
        ("$id", s.Id),
        ("$folder", Folders.Normalize(s.Folder)),
        ("$key", Folders.Key(s.Folder)),
        ("$title", s.Title),
        ("$created", Timestamps.Utc(s.CreatedAt)),
        ("$used", Timestamps.Utc(s.LastUsedAt)),
        ("$agent", s.LastAgent),
        ("$model", s.LastModel),
        ("$effort", s.ReasoningEffort),
        ("$pid", s.LivePid),
        ("$parent", s.ParentId),
        ("$goal", s.Goal),
        ("$schedule", ScheduleJson.Write(s.Schedule)),
    ];

    private static SessionInfo ReadSession(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Folder = r.GetString(1),
        Title = r.GetString(2),
        CreatedAt = Timestamps.ParseUtc(r.GetString(3)),
        LastUsedAt = Timestamps.ParseUtc(r.GetString(4)),
        LastAgent = Str(r, 5),
        LastModel = Str(r, 6),
        ReasoningEffort = Str(r, 7),
        LivePid = r.IsDBNull(8) ? null : r.GetInt32(8),
        MessageCount = r.GetInt32(9),
        Size = r.GetInt64(10),
        Started = r.GetInt32(11) != 0,
        ParentId = Str(r, 12),
        Goal = Str(r, 13),
        Schedule = ScheduleJson.Read(Str(r, 14)),
    };

    private static (string, object?)[] MessageParameters(Message m) =>
    [
        ("$id", m.Id),
        ("$s", m.SessionId),
        ("$seq", m.Seq),
        ("$role", m.Role == Role.User ? "user" : "assistant"),
        ("$agent", m.AgentHash),
        ("$mname", m.Model.Name),
        ("$provider", m.Model.Provider),
        ("$mid", m.Model.Id),
        ("$created", Timestamps.Utc(m.CreatedAt)),
        ("$completed", m.CompletedAt is { } c ? Timestamps.Utc(c) : null),
        ("$state", m.State.ToString().ToLowerInvariant()),
        ("$synthetic", m.Synthetic ? 1 : 0),
        ("$source", m.Source),
        ("$sub", m.SubagentId),
        ("$finish", m.Finish),
        ("$error", m.Error),
    ];

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private void WriteParts(Message message)
    {
        for (int i = 0; i < message.Parts.Count; i++)
        {
            var (kind, text, data) = PartCodec.Encode(message.Parts[i]);
            Exec(
                "INSERT INTO parts (id, message_id, seq, kind, text, data) VALUES ($id, $m, $seq, $kind, $text, $data)",
                ("$id", message.Parts[i].Id),
                ("$m", message.Id),
                ("$seq", i),
                ("$kind", kind),
                ("$text", text),
                ("$data", data));
        }
    }

    // ---- plumbing
    private int Exec([ConstantExpected] string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return command.ExecuteNonQuery();
    }

    private List<T> Query<T>([ConstantExpected] string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "sql is [ConstantExpected] here and in Exec and Query, so CA1857 fails the build for any caller that passes a non-constant.")]
    private SqliteCommand Command([ConstantExpected] string sql, (string Name, object? Value)[] parameters)
    {
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }
}
