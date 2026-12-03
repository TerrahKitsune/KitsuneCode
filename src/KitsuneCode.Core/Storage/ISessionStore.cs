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

    /// <summary>The id and <see cref="Message.Seq"/> of the session's own last message, or null when it has none.</summary>
    (string Id, int Seq)? LastMessage(string sessionId);

    /// <summary>Deletes the session's messages with <see cref="Message.Seq"/> from <paramref name="fromSeq"/> on, with their parts and usage; from 1 (or less) it deletes all of them and all usage, the title call's included. The session stays.</summary>
    void DeleteMessagesFrom(string sessionId, int fromSeq);

    void AddUsage(UsageRecord usage);

    IReadOnlyList<UsageRecord> Usage(string sessionId);
}
