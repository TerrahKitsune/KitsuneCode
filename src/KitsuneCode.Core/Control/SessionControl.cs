using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>The session is known but no <c>kc</c> has it open.</summary>
public sealed class SessionNotLiveException(string sessionId) : SessionException($"Session {sessionId} is not live.");

/// <summary>
/// Sees and works the running sessions: the one API behind <c>kc sessions --live</c>, <c>status</c>, <c>read</c>,
/// <c>send</c>, <c>cancel</c> and <c>events</c>, and meant to be called by agent tools as well. Which sessions are live
/// comes from the session locks, and a recorded pid whose lock is free is cleared.
/// </summary>
public sealed class SessionControl(KitsunePaths paths, ISessionStore store)
{
    bool IsLive(string sessionId) => SessionLock.IsHeld(paths.SessionLogDir(sessionId));

    SessionInfo Known(string sessionId) => store.GetSession(sessionId) ?? throw new SessionException($"No session {sessionId}.");

    void RequireLive(string sessionId)
    {
        Known(sessionId);
        if (!IsLive(sessionId)) throw new SessionNotLiveException(sessionId);
    }

    /// <summary>The live sessions of a folder (every folder when <paramref name="folder"/> is null), newest first.</summary>
    public async Task<IReadOnlyList<SessionStatus>> ListLiveAsync(string? folder, CancellationToken cancellationToken)
    {
        var live = new List<SessionStatus>();
        foreach (var row in store.ListRecordedLive(folder))
        {
            if (!IsLive(row.Id))
            {
                if (row.LivePid is { } stale) store.Release(row.Id, stale);
                continue;
            }
            live.Add(await LiveStatusAsync(row, cancellationToken));
        }
        return live;
    }

    async Task<SessionStatus> LiveStatusAsync(SessionInfo row, CancellationToken cancellationToken)
    {
        try { return await ControlClient.StatusAsync(row.Id, cancellationToken); }
        catch (SessionException) { return SessionStatus.FromStore(row, LastContextTokens(row.Id), live: true, SessionStatus.Unknown); }
    }

    long LastContextTokens(string sessionId) => store.Usage(sessionId).LastOrDefault(u => u.Purpose.Length == 0)?.PromptTokens ?? 0;

    /// <summary>One session's details: from the live process when it is live, from the store otherwise.</summary>
    public async Task<SessionStatus> StatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        var row = Known(sessionId);
        if (IsLive(sessionId)) return await LiveStatusAsync(row, cancellationToken);
        if (row.LivePid is { } stale) store.Release(sessionId, stale);
        return SessionStatus.FromStore(row, LastContextTokens(sessionId), live: false, SessionStatus.NotLive);
    }

    /// <summary>The last <paramref name="last"/> messages (all when null), from the store, so it works for sessions that aren't live.</summary>
    public IReadOnlyList<Message> Read(string sessionId, int? last)
    {
        Known(sessionId);
        var messages = store.Messages(sessionId);
        return last is { } n ? [.. messages.Skip(Math.Max(0, messages.Count - n))] : messages;
    }

    /// <summary><see cref="Read"/> in the export format (<c>formatVersion</c>, messages with parts).</summary>
    public JsonObject ReadJson(string sessionId, int? last)
    {
        Known(sessionId);
        return SessionExporter.Export(store, sessionId, last);
    }

    /// <summary>Delivers a user message: <see cref="ControlTarget.Queued"/> for a running session, <see cref="ControlTarget.Started"/> for an idle one.</summary>
    public async Task<string> SendAsync(string sessionId, string text, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "send", ["text"] = text }, cancellationToken);
        return reply["result"]!.GetValue<string>();
    }

    /// <summary>Cancels the running turn: <see cref="ControlTarget.Cancelled"/>, or <see cref="ControlTarget.NothingRunning"/>.</summary>
    public async Task<string> CancelAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "cancel" }, cancellationToken);
        return reply["result"]!.GetValue<string>();
    }

    /// <summary>Follows the session's events as JSON lines until it closes its pipe.</summary>
    public IAsyncEnumerable<string> EventsAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        return ControlClient.EventsAsync(sessionId, cancellationToken);
    }
}
