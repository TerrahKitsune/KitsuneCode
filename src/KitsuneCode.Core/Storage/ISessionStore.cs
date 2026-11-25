using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Storage;

/// <summary>Where sessions live. The SQLite implementation is in <c>KitsuneCode.Storage.Sqlite</c>.</summary>
public interface ISessionStore : IDisposable
{
    void CreateSession(SessionInfo session);
    SessionInfo? GetSession(string id);
    /// <summary>Sessions of one folder (normalised, case-insensitive), or all when <paramref name="folder"/> is null; newest first.</summary>
    IReadOnlyList<SessionInfo> ListSessions(string? folder);
    void UpdateSession(SessionInfo session);
    /// <summary>Sessions that record a live process, started or not (a fresh full-screen session has no message yet), of one folder or all; newest first. A recorded pid may be stale: the session lock decides.</summary>
    IReadOnlyList<SessionInfo> ListRecordedLive(string? folder);
    /// <summary>Removes a session and all its rows.</summary>
    void DeleteSession(string id);
    /// <summary>The text of the user messages sent in a folder (all its sessions), newest first, at most <paramref name="limit"/>; synthetic ones are left out.</summary>
    IReadOnlyList<string> UserPrompts(string folder, int limit);
    IReadOnlyList<ProjectInfo> ListProjects();
    /// <summary>Deletes sessions that were never started (no message), an hour old at least, that <paramref name="isOpen"/> says no kc has open (left by a killed kc); returns their ids, whose log folders are left to the caller.</summary>
    IReadOnlyList<string> DeleteAbandonedSessions(Func<string, bool> isOpen);

    /// <summary>Moves every session of <paramref name="oldFolder"/> to <paramref name="newFolder"/>; returns how many.</summary>
    int MoveFolder(string oldFolder, string newFolder);

    /// <summary>The sessions started by <paramref name="parentId"/>, oldest first, started or not.</summary>
    IReadOnlyList<SessionInfo> Children(string parentId);

    /// <summary>
    /// Releases the session: clears its live process mark, but only when <paramref name="pid"/> is the process that holds it, so a
    /// process that lost the session to another never clears the other's mark.
    /// </summary>
    void Release(string sessionId, int pid);

    /// <summary>Remembers that the model read or wrote <paramref name="path"/> when its modification time (UTC) was <paramref name="lastWriteUtc"/>.</summary>
    void SaveFileRead(string sessionId, string path, DateTime lastWriteUtc);
    /// <summary>The files the model has read or written in the session, with the modification time it saw.</summary>
    IReadOnlyList<(string Path, DateTime LastWriteUtc)> FileReads(string sessionId);

    void SaveAgentSnapshot(string sessionId, AgentSnapshot snapshot);
    IReadOnlyList<AgentSnapshot> AgentSnapshots(string sessionId);

    /// <summary>Adds a message (with its parts) and gives it the next <see cref="Message.Seq"/>.</summary>
    void AppendMessage(Message message);
    /// <summary>Rewrites a message's fields and parts as they stand now.</summary>
    void UpdateMessage(Message message);
    /// <summary>The session's own messages; with <paramref name="subagents"/>, also those of its sub-agent runs (<see cref="Message.SubagentId"/>), in time order.</summary>
    IReadOnlyList<Message> Messages(string sessionId, bool subagents = false);
    /// <summary>Deletes the session's messages with <see cref="Message.Seq"/> from <paramref name="fromSeq"/> on, with their parts and usage; from 1 (or less) it deletes all of them and all usage, the title call's included. The session stays.</summary>
    void DeleteMessagesFrom(string sessionId, int fromSeq);

    void AddUsage(UsageRecord usage);
    IReadOnlyList<UsageRecord> Usage(string sessionId);
}

public sealed class SessionInfo
{
    public required string Id { get; init; }
    public required string Folder { get; set; }
    public string Title { get; set; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LastAgent { get; set; }
    public string? LastModel { get; set; }
    public string? ReasoningEffort { get; set; }
    public int? LivePid { get; set; }
    /// <summary>Messages and their text size, filled by listings.</summary>
    public int MessageCount { get; set; }
    public long Size { get; set; }
    /// <summary>True once a real (non-synthetic) message was sent in the session, so notes like the /cd one don't start it and /clear doesn't un-start it.</summary>
    public bool Started { get; set; }
    /// <summary>The session that started this one as a child with the session tools, or null for a session a person started.</summary>
    public string? ParentId { get; set; }
    /// <summary>The title, or a placeholder for a session without one.</summary>
    public string DisplayTitle => Display(Title);

    /// <summary><paramref name="title"/>, or a placeholder when a session has none.</summary>
    public static string Display(string title) => title.Length > 0 ? title : "(untitled)";
}

public sealed record ProjectInfo(string Folder, int Sessions, DateTimeOffset LastUsedAt);

/// <summary>An agent configuration as one session used it, stored once per hash.</summary>
public sealed record AgentSnapshot(string Hash, string Name, string Json);

/// <summary>One model call's usage.</summary>
public sealed class UsageRecord
{
    public required string SessionId { get; init; }
    public string? MessageId { get; init; }
    public required ModelRef Model { get; init; }
    public required string AgentHash { get; init; }
    public long PromptTokens { get; init; }
    public long CachedTokens { get; init; }
    public long OutputTokens { get; init; }
    /// <summary>Null when the provider doesn't count reasoning separately (llama.cpp).</summary>
    public long? ReasoningTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
    public required string Finish { get; init; }
    public long DurationMs { get; init; }
    public long? TimeToFirstTokenMs { get; init; }
    /// <summary>llama.cpp's <c>timings</c> object as received.</summary>
    public string? Timings { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Empty for the conversation's own calls; <c>title</c> for the title call; <c>subagent</c> for every call a sub-agent made.</summary>
    public string Purpose { get; init; } = "";
}

public static class Folders
{
    /// <summary>The form sessions are matched by: full path, no trailing separator, case-insensitive on Windows.</summary>
    public static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    public static string Key(string folder) => OperatingSystem.IsWindows() ? Normalize(folder).ToLowerInvariant() : Normalize(folder);
}
