using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>The session is known but no <c>kc</c> has it open.</summary>
public sealed class SessionNotLiveException(string sessionId) : SessionException($"Session {sessionId} is not live.");

/// <summary>No session has this id.</summary>
public sealed class UnknownSessionException(string sessionId) : SessionException($"No session {sessionId}.");

/// <summary>
/// Sees and works the running sessions: the one API behind <c>kc sessions --live</c>, <c>status</c>, <c>read</c>,
/// <c>send</c>, <c>cancel</c> and <c>events</c>, and meant to be called by agent tools as well. Which sessions are live
/// comes from the session locks, and a recorded pid whose lock is free is cleared.
/// </summary>
public sealed class SessionControl(KitsunePaths paths, ISessionStore store)
{
    static readonly TimeSpan GoneTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan GonePoll = TimeSpan.FromMilliseconds(50);

    bool IsLive(string sessionId) => SessionLock.IsHeld(paths.SessionLogDir(sessionId));

    SessionInfo Known(string sessionId) => store.GetSession(sessionId) ?? throw new UnknownSessionException(sessionId);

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
        catch (SessionException) { return SessionStatus.FromStore(row, LastContextTokens(row.Id), live: true, SessionStatus.Ending); }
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

    /// <summary>
    /// The last <paramref name="last"/> messages (all when null), from the store, so it works for sessions that aren't live.
    /// With <paramref name="subagents"/> the messages of the sub-agent runs that started within them are in it too, marked by
    /// <see cref="Message.SubagentId"/>, in time order.
    /// </summary>
    public IReadOnlyList<Message> Read(string sessionId, int? last, bool subagents = false)
    {
        Known(sessionId);
        var messages = store.Messages(sessionId, subagents);
        if (last is not { } n) return messages;
        var own = messages.Where(m => m.SubagentId is null).ToList();
        var kept = own.Skip(Math.Max(0, own.Count - n)).ToList();
        if (kept.Count == 0) return [];
        int from = kept[0].Seq;
        return [.. messages.Where(m => m.Seq >= from)];
    }

    /// <summary>The stored sessions of a folder (every folder when <paramref name="folder"/> is null), newest first, as the <c>--json</c> shape of <c>kc sessions</c>: <c>sessions</c> with id, folder, title, UTC times, last agent and model, message count, size and whether a kc has it open.</summary>
    public JsonObject ListJson(string? folder)
    {
        var sessions = new JsonArray();
        foreach (var s in store.ListSessions(folder))
            sessions.Add(new JsonObject
            {
                ["id"] = s.Id, ["folder"] = s.Folder, ["title"] = s.Title,
                ["createdAt"] = Timestamps.Utc(s.CreatedAt), ["lastUsedAt"] = Timestamps.Utc(s.LastUsedAt),
                ["lastAgent"] = s.LastAgent, ["lastModel"] = s.LastModel, ["messages"] = s.MessageCount, ["size"] = s.Size,
                ["live"] = s.LivePid is not null && IsLive(s.Id),
            });
        return new JsonObject { ["sessions"] = sessions };
    }

    /// <summary>What the session did: turns, steps, finishes, tools, tokens, compactions, kc's own messages and time.</summary>
    public SessionStats Stats(string sessionId)
    {
        Known(sessionId);
        return SessionStats.Compute(store, sessionId);
    }

    /// <summary><see cref="Read"/> in the export format (<c>formatVersion</c>, messages with parts).</summary>
    public JsonObject ReadJson(string sessionId, int? last, bool subagents = false)
    {
        Known(sessionId);
        return SessionExporter.Export(store, sessionId, last, subagents);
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
        if (reply["ending"]?.GetValue<bool>() == true) await WaitUntilGoneAsync(sessionId, cancellationToken);
        return reply["result"]!.GetValue<string>();
    }

    /// <summary>Follows the session's events as JSON lines until it closes its pipe.</summary>
    public IAsyncEnumerable<string> EventsAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        return ControlClient.EventsAsync(sessionId, cancellationToken);
    }
    /// <summary>Sends, then waits for the turn to end or the session to ask for input; see <see cref="WaitOutcome"/>.</summary>
    public async Task<WaitOutcome> SendAndWaitAsync(string sessionId, string text, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "send", ["text"] = text, ["wait"] = true };
        if (timeout is { } t) request["timeoutMs"] = t.TotalMilliseconds;
        return WaitOutcome.FromReply(await ControlClient.RequestAsync(sessionId, request, cancellationToken, Timeout.InfiniteTimeSpan));
    }

    /// <summary>Waits for the running turn to end or the session to ask for input; an idle session answers at once.</summary>
    public async Task<WaitOutcome> WaitAsync(string sessionId, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "wait" };
        if (timeout is { } t) request["timeoutMs"] = t.TotalMilliseconds;
        return WaitOutcome.FromReply(await ControlClient.RequestAsync(sessionId, request, cancellationToken, Timeout.InfiniteTimeSpan));
    }

    /// <summary>What the session is waiting for the user to answer, oldest first.</summary>
    public async Task<IReadOnlyList<PendingInfo>> PendingAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "pending" }, cancellationToken);
        return [.. reply["pending"]!.AsArray().Select(p => PendingInfo.FromJson(p!.AsObject()))];
    }

    /// <summary>Answers pending input through the same path as the dialog; the first answer wins, a late one is refused.</summary>
    public async Task AnswerAsync(string sessionId, string pendingId, JsonObject answer, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "answer", ["id"] = pendingId, ["answer"] = answer }, cancellationToken);
    }

    /// <summary>Switches agent, model or effort (<see cref="ControlTarget.SwitchAgent"/> and so on) between turns; returns the new status.</summary>
    public async Task<SessionStatus> SwitchAsync(string sessionId, string what, string value, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = what, ["value"] = value }, cancellationToken);
        return SessionStatus.FromJson(reply["status"]!.AsObject());
    }

    /// <summary>Ends a <c>kc run --cli-interactive</c> session.</summary>
    public async Task EndAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "end" }, cancellationToken);
        await WaitUntilGoneAsync(sessionId, cancellationToken);
    }

    /// <summary>Returns once the session's process has released its lock (it is gone), or after a short while if it is slow to exit.</summary>
    async Task WaitUntilGoneAsync(string sessionId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + GoneTimeout;
        while (IsLive(sessionId) && DateTime.UtcNow < deadline) await Task.Delay(GonePoll, cancellationToken);
    }
}

/// <summary>
/// How a wait ended: the turn <c>finished</c> (with its <c>done</c> event and the final answer), the session is
/// <c>pending</c> input, or the wait <c>timeout</c> ran out. <see cref="ExitCode"/> is the CLI's.
/// </summary>
public sealed record WaitOutcome(string Outcome, JsonObject? Done, string? Answer, IReadOnlyList<PendingInfo> Pending, string? SendResult)
{
    public int ExitCode => Outcome switch
    {
        "pending" => Agent.ExitCode.InputPending,
        "timeout" => Agent.ExitCode.Timeout,
        _ => Done?["exit"]?.GetValue<int>() ?? Agent.ExitCode.Ok,
    };

    public static WaitOutcome FromReply(JsonObject reply) => new(
        reply["outcome"]!.GetValue<string>(), reply["done"]?.AsObject(), reply["answer"]?.GetValue<string>(),
        reply["pending"] is JsonArray pending ? [.. pending.Select(p => PendingInfo.FromJson(p!.AsObject()))] : [],
        reply["result"]?.GetValue<string>());

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["outcome"] = Outcome, ["exit"] = ExitCode, ["answer"] = Answer };
        if (SendResult is not null) json["result"] = SendResult;
        if (Done is not null) json["done"] = Done.DeepClone();
        if (Pending.Count > 0) json["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)p.ToJson())]);
        return json;
    }
}
