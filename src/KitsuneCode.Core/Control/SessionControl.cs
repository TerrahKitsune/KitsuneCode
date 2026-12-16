using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Sees and works the running sessions: the one API behind <c>kc sessions --live</c>, <c>status</c>, <c>read</c>,
/// <c>send</c>, <c>cancel</c> and <c>events</c>, and meant to be called by agent tools as well. Which sessions are live
/// comes from the session locks, and a recorded pid whose lock is free is cleared.
/// </summary>
public sealed class SessionControl(KitsunePaths paths, ISessionStore store)
{
    private static readonly TimeSpan GoneTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan GonePoll = TimeSpan.FromMilliseconds(50);

    // A command may wait for an MCP server to answer.
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The live sessions of a folder (every folder when <paramref name="folder"/> is null), newest first.</summary>
    public async Task<IReadOnlyList<SessionStatus>> ListLiveAsync(string? folder, CancellationToken cancellationToken)
    {
        var live = new List<SessionStatus>();
        foreach (var row in store.ListRecordedLive(folder))
        {
            if (!IsLive(row.Id))
            {
                if (row.LivePid is { } stale)
                {
                    store.Release(row.Id, stale);
                }

                continue;
            }
            live.Add(await LiveStatusAsync(row, cancellationToken));
        }
        return live;
    }

    /// <summary>One session's details: from the live process when it is live, from the store otherwise.</summary>
    public async Task<SessionStatus> StatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        var row = Known(sessionId);
        if (IsLive(sessionId))
        {
            return await LiveStatusAsync(row, cancellationToken);
        }

        if (row.LivePid is { } stale)
        {
            store.Release(sessionId, stale);
        }

        return SessionStatus.FromStore(row, LastContextTokens(sessionId), live: false, SessionStatus.NotLive, store.LastMessage(sessionId));
    }

    /// <summary>
    /// The last <paramref name="last"/> messages (all when null), from the store, so it works for sessions that aren't live.
    /// With <paramref name="subagents"/> the messages of the sub-agent runs that started within them are in it too, marked by
    /// <see cref="Message.SubagentId"/>, in time order.
    /// </summary>
    public IReadOnlyList<Message> Read(string sessionId, int? last, bool subagents = false)
    {
        Known(sessionId);
        if (last is not { } n)
        {
            return store.Messages(sessionId, subagents);
        }

        if (n < 1)
        {
            return [];
        }

        // A session with fewer messages than asked for gives all it has.
        return store.Messages(sessionId, subagents, store.SeqOfLast(sessionId, n) ?? 0);
    }

    /// <summary>
    /// What <see cref="Read"/> returns as events (<see cref="SessionReplay"/>): the session's line, then the events of its messages.
    /// </summary>
    public IReadOnlyList<SessionEvent> Replay(string sessionId, int? last, bool subagents = false)
    {
        var info = Known(sessionId);
        var agentNames = store.AgentSnapshots(sessionId).ToDictionary(s => s.Hash, s => s.Name);
        return [.. SessionReplay.Of(info, Read(sessionId, last, subagents), agentNames)];
    }

    /// <summary>The events after message <paramref name="from"/>, from the store (see <see cref="SessionReplay.Since"/>): what a client that has everything up to it is missing.</summary>
    public IReadOnlyList<SessionEvent> ReplaySince(string sessionId, string from, int? last)
    {
        Known(sessionId);
        var agentNames = store.AgentSnapshots(sessionId).ToDictionary(s => s.Hash, s => s.Name);

        // Only what can be in the answer is read: from the message the client has, or from one before the last ones it asks for, whichever is later.
        // The one extra message is what lets the replay see that there was more than it was asked for.
        int fromSeq = store.SeqOf(sessionId, from) ?? 0;
        int capSeq = last is { } n ? store.SeqOfLast(sessionId, n + 1) ?? 0 : 0;
        return [.. SessionReplay.Since(store.Messages(sessionId, fromSeq: Math.Max(fromSeq, capSeq)), from, last, agentNames)];
    }

    /// <summary>The events of what the model sees (<see cref="AgentSession.ContextOf"/>), from the store, so it answers for a session that is not open.</summary>
    public IReadOnlyList<SessionEvent> ReplayContext(string sessionId)
    {
        var info = Known(sessionId);
        var agentNames = store.AgentSnapshots(sessionId).ToDictionary(s => s.Hash, s => s.Name);
        return [.. SessionReplay.ContextOf(info, store.Messages(sessionId), agentNames)];
    }

    /// <summary>The stored sessions of a folder (every folder when <paramref name="folder"/> is null), newest first, as the <c>--json</c> shape of <c>kc sessions</c>: <c>sessions</c> with id, folder, title, UTC times, last agent and model, message count, size and whether a kc has it open.</summary>
    public JsonObject ListJson(string? folder)
    {
        var sessions = new JsonArray();
        foreach (var s in store.ListSessions(folder))
        {
            sessions.Add(new JsonObject
            {
                ["id"] = s.Id, ["folder"] = s.Folder, ["title"] = s.Title,
                ["createdAt"] = Timestamps.Utc(s.CreatedAt), ["lastUsedAt"] = Timestamps.Utc(s.LastUsedAt),
                ["lastAgent"] = s.LastAgent, ["lastModel"] = s.LastModel, ["messages"] = s.MessageCount, ["size"] = s.Size,
                ["live"] = s.LivePid is not null && IsLive(s.Id),
                ["goal"] = s.Goal,
                ["schedule"] = SessionStatus.ScheduleJson(s.Schedule),
            });
        }

        return new JsonObject { ["sessions"] = sessions };
    }

    /// <summary>What the session did: turns, steps, finishes, tools, tokens, compactions, kc's own messages and time.</summary>
    public SessionStats Stats(string sessionId)
    {
        Known(sessionId);
        return SessionStats.Compute(store, sessionId);
    }

    /// <summary>
    /// Delivers a user message: <see cref="ControlTarget.Queued"/> for a running session, <see cref="ControlTarget.Started"/> for an idle one. <paramref name="images"/> are
    /// image files (full paths) that go with it, as images attached in the window do; a model that can't see images refuses the message.
    /// </summary>
    public async Task<string> SendAsync(string sessionId, string text, CancellationToken cancellationToken, IReadOnlyList<string>? images = null)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, SendRequest(text, images), cancellationToken);
        return reply["result"]!.GetValue<string>();
    }

    /// <summary>The session's MCP servers: name, transport, state, tool count and error, from the live session (their state is not stored).</summary>
    public async Task<IReadOnlyList<McpServerStatus>> McpServersAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "mcp" }, cancellationToken);
        return [.. reply["servers"]!.AsArray().Select(s => McpServerJson.FromJson(s!.AsObject()))];
    }

    /// <summary>The messages waiting for the running turn, oldest first.</summary>
    public async Task<IReadOnlyList<QueuedInfo>> QueuedAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "queue" }, cancellationToken);
        return [.. reply["queued"]!.AsArray().Select(q => QueuedInfo.FromJson(q!.AsObject()))];
    }

    /// <summary>Takes a message back out of the queue and returns it; a <see cref="SessionException"/> when the turn has taken it already.</summary>
    public async Task<QueuedInfo> UnqueueAsync(string sessionId, string queuedId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "unqueue", ["id"] = queuedId }, cancellationToken);
        return QueuedInfo.FromJson(reply["removed"]!.AsObject());
    }

    /// <summary>Cancels the running turn: <see cref="ControlTarget.Cancelled"/>, or <see cref="ControlTarget.NothingRunning"/>.</summary>
    public async Task<string> CancelAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "cancel" }, cancellationToken);
        if (reply["ending"]?.GetValue<bool>() == true)
        {
            await WaitUntilGoneAsync(sessionId, cancellationToken);
        }

        return reply["result"]!.GetValue<string>();
    }

    /// <summary>
    /// Follows the session's events as JSON lines, handed to <paramref name="onLine"/>, from <see cref="FollowOptions.From"/> on when given, until the
    /// session closes its pipe. With <see cref="FollowOptions.UntilDone"/> it ends where <see cref="WaitAsync"/> ends and returns that outcome.
    /// </summary>
    public async Task<WaitOutcome?> FollowAsync(string sessionId, FollowOptions options, Func<string, Task> onLine, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "events" };
        if (options.From is { } from)
        {
            request["from"] = from;
        }

        if (options.Last is { } last)
        {
            request["last"] = last;
        }

        if (options.UntilDone)
        {
            request["untilDone"] = true;
        }

        return await FollowAsync(sessionId, request, options.Timeout, onLine, cancellationToken);
    }

    /// <summary>Sends, with the events of the turn that takes the message handed to <paramref name="onLine"/> from its first to its <c>done</c>; the outcome is as <see cref="SendAndWaitAsync"/>'s.</summary>
    public async Task<WaitOutcome?> SendAndFollowAsync(string sessionId, string text, TimeSpan? timeout, Func<string, Task> onLine, CancellationToken cancellationToken, IReadOnlyList<string>? images = null)
    {
        RequireLive(sessionId);
        var request = SendRequest(text, images);
        request["events"] = true;
        return await FollowAsync(sessionId, request, timeout, onLine, cancellationToken);
    }

    /// <summary>Runs a command that starts a run (<c>compact</c>, <c>continue</c>, a skill) and waits for the run to end, as <see cref="SendAndWaitAsync"/> does.</summary>
    public async Task<WaitOutcome> CommandAndWaitAsync(string sessionId, string name, string argument, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "command", ["name"] = name, ["argument"] = argument, ["wait"] = true };
        if (timeout is { } t)
        {
            request["timeoutMs"] = t.TotalMilliseconds;
        }

        return WaitOutcome.FromReply(await ControlClient.RequestAsync(sessionId, request, cancellationToken, WaitReplyTimeout(timeout, CommandTimeout)));
    }

    /// <summary>Runs a command that starts a run, with the events of the run handed to <paramref name="onLine"/> until its <c>done</c>.</summary>
    public async Task<WaitOutcome?> CommandAndFollowAsync(string sessionId, string name, string argument, TimeSpan? timeout, Func<string, Task> onLine, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        return await FollowAsync(sessionId, new JsonObject { ["cmd"] = "command", ["name"] = name, ["argument"] = argument, ["events"] = true }, timeout, onLine, cancellationToken, CommandTimeout);
    }

    /// <summary>Sends, then waits for the turn to end or the session to ask for input; see <see cref="WaitOutcome"/>.</summary>
    public async Task<WaitOutcome> SendAndWaitAsync(string sessionId, string text, TimeSpan? timeout, CancellationToken cancellationToken, IReadOnlyList<string>? images = null)
    {
        RequireLive(sessionId);
        var request = SendRequest(text, images);
        request["wait"] = true;
        if (timeout is { } t)
        {
            request["timeoutMs"] = t.TotalMilliseconds;
        }

        return WaitOutcome.FromReply(await ControlClient.RequestAsync(sessionId, request, cancellationToken, WaitReplyTimeout(timeout, CommandTimeout)));
    }

    /// <summary>Waits for the running turn to end or the session to ask for input; an idle session answers at once.</summary>
    public async Task<WaitOutcome> WaitAsync(string sessionId, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "wait" };
        if (timeout is { } t)
        {
            request["timeoutMs"] = t.TotalMilliseconds;
        }

        return WaitOutcome.FromReply(await ControlClient.RequestAsync(sessionId, request, cancellationToken, WaitReplyTimeout(timeout, ControlClient.ReplyTimeout)));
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

    /// <summary>
    /// Answers pending input and follows the turn that carries on, on one connection that is attached before the answer is given: every event from the
    /// <c>answered</c> one on goes to <paramref name="onLine"/>, until the turn ends, asks again or the timeout runs out. A refusal is a <see cref="SessionException"/>.
    /// </summary>
    public async Task<WaitOutcome?> AnswerAndFollowAsync(string sessionId, string pendingId, JsonObject answer, TimeSpan? timeout, Func<string, Task> onLine, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var request = new JsonObject { ["cmd"] = "answer", ["id"] = pendingId, ["answer"] = answer, ["events"] = true };
        return await FollowAsync(sessionId, request, timeout, onLine, cancellationToken);
    }

    /// <summary>Switches agent, model or effort (<see cref="ControlTarget.SwitchAgent"/> and so on) between turns; returns the new status.</summary>
    public async Task<SessionStatus> SwitchAsync(string sessionId, string what, string value, CancellationToken cancellationToken) =>
        (await CommandAsync(sessionId, what, value, cancellationToken)).Status;

    /// <summary>
    /// Runs a console command of the session (<c>title</c>, <c>undo</c>, <c>compact</c> and the rest of <see cref="ConsoleCommands"/>) and returns its status after it, with what it did.
    /// A refusal (an unknown command, a turn in progress, a dialog open in the window) is a <see cref="SessionException"/>.
    /// </summary>
    public async Task<(SessionStatus Status, CommandResult Result)> CommandAsync(string sessionId, string name, string argument, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        var reply = await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "command", ["name"] = name, ["argument"] = argument }, cancellationToken, CommandTimeout);
        UndoneTurn? undone = reply["undone"] is JsonObject taken
            ? new UndoneTurn(taken["prompt"]!.GetValue<string>(), [.. taken["changedFiles"]!.AsArray().Select(f => f!.GetValue<string>())])
            : null;
        return (SessionStatus.FromJson(reply["status"]!.AsObject()), new CommandResult(reply["result"]!.GetValue<string>(), undone));
    }

    /// <summary>Ends a <c>kc run --cli-interactive</c> session.</summary>
    public async Task EndAsync(string sessionId, CancellationToken cancellationToken)
    {
        RequireLive(sessionId);
        await ControlClient.RequestAsync(sessionId, new JsonObject { ["cmd"] = "end" }, cancellationToken);
        await WaitUntilGoneAsync(sessionId, cancellationToken);
    }

    /// <summary>
    /// How long the reply to a wait may take: for ever without a timeout, and with one the timeout plus <paramref name="margin"/>, the time the
    /// session has to start what is waited for and to answer. A session that does not answer at all is then given up instead of waited for.
    /// </summary>
    internal static TimeSpan WaitReplyTimeout(TimeSpan? timeout, TimeSpan margin) => timeout is { } given ? given + margin : Timeout.InfiniteTimeSpan;

    private static JsonObject SendRequest(string text, IReadOnlyList<string>? images)
    {
        var request = new JsonObject { ["cmd"] = "send", ["text"] = text };
        if (images is { Count: > 0 })
        {
            request["images"] = new JsonArray([.. images.Select(i => (JsonNode)JsonValue.Create(i)!)]);
        }

        return request;
    }

    private static async Task<WaitOutcome?> FollowAsync(string sessionId, JsonObject request, TimeSpan? timeout, Func<string, Task> onLine, CancellationToken cancellationToken, TimeSpan? replyTimeout = null)
    {
        if (timeout is { } t)
        {
            request["timeoutMs"] = t.TotalMilliseconds;
        }

        var outcome = await ControlClient.FollowAsync(sessionId, request, onLine, cancellationToken, replyTimeout);
        return outcome is null ? null : WaitOutcome.FromReply(outcome);
    }

    private bool IsLive(string sessionId) => SessionLock.IsHeld(paths.SessionLogDir(sessionId));

    private SessionInfo Known(string sessionId) => store.GetSession(sessionId) ?? throw new UnknownSessionException(sessionId);

    private void RequireLive(string sessionId)
    {
        Known(sessionId);
        if (!IsLive(sessionId))
        {
            throw new SessionNotLiveException(sessionId);
        }
    }

    private async Task<SessionStatus> LiveStatusAsync(SessionInfo row, CancellationToken cancellationToken)
    {
        try
        {
            return await ControlClient.StatusAsync(row.Id, cancellationToken);
        }
        catch (SessionException)
        {
            return SessionStatus.FromStore(row, LastContextTokens(row.Id), live: true, SessionStatus.Ending, store.LastMessage(row.Id));
        }
    }

    private long LastContextTokens(string sessionId) => store.Usage(sessionId).LastOrDefault(u => u.Purpose.Length == 0)?.PromptTokens ?? 0;

    /// <summary>Returns once the session's process has released its lock (it is gone), or after a short while if it is slow to exit.</summary>
    private async Task WaitUntilGoneAsync(string sessionId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + GoneTimeout;
        while (IsLive(sessionId) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(GonePoll, cancellationToken);
        }
    }
}
