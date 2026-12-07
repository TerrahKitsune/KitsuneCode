using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>
/// One session as the control API reports it: from the live process when the session is live (state, context), from
/// the store otherwise. <see cref="ToJson"/> is the versioned shape of <c>--json</c>.
/// </summary>
public sealed record SessionStatus(
    string Id,
    string Folder,
    string Title,
    string? Agent,
    string? Model,
    string? Effort,
    bool Live,
    int? Pid,
    string State,
    long ContextTokens,
    int? ContextWindow,
    int Messages,
    int Queued,
    string? LastMessageId,
    int LastSeq,
    DateTimeOffset LastUsedAt,
    string? Goal = null)
{
    public const int FormatVersion = 1;
    public const string Idle = "idle";
    public const string Running = "running";
    public const string NotLive = "not live";

    /// <summary>The lock is held but the pipe does not answer: the process is shutting down (or has only just started).</summary>
    public const string Ending = "ending";

    public double? ContextPercent => ContextWindow is > 0 ? 100.0 * ContextTokens / ContextWindow : null;

    /// <summary>Read from the open session itself.</summary>
    public static SessionStatus Of(AgentSession session, bool running, string? waiting, int pid) => new(
        session.Id,
        session.WorkingFolder,
        session.Info.Title,
        session.Agent.Name,
        session.Model.Name,
        session.EffectiveEffort,
        Live: true,
        pid,
        waiting ?? (running ? Running : Idle),
        session.ContextTokens,
        session.ContextWindow,
        session.MessageCount,
        session.QueuedCount,
        session.LastMessageId,
        session.LastSeq,
        session.Info.LastUsedAt,
        session.Goal);

    /// <summary>Read from the store. The context window is a config matter, so a stored status has none.</summary>
    public static SessionStatus FromStore(SessionInfo info, long contextTokens, bool live, string state, (string Id, int Seq)? lastMessage = null) => new(
        info.Id,
        info.Folder,
        info.Title,
        info.LastAgent,
        info.LastModel,
        info.ReasoningEffort,
        live,
        live ? info.LivePid : null,
        state,
        contextTokens,
        null,
        info.MessageCount,
        0,
        lastMessage?.Id,
        lastMessage?.Seq ?? 0,
        info.LastUsedAt,
        info.Goal);

    public static SessionStatus FromJson(JsonObject json) => new(
        (string)json["id"]!,
        (string)json["folder"]!,
        (string)json["title"]!,
        (string?)json["agent"],
        (string?)json["model"],
        (string?)json["effort"],
        (bool)json["live"]!,
        (int?)json["pid"],
        (string)json["state"]!,
        (long)json["contextTokens"]!,
        (int?)json["contextWindow"],
        (int)json["messages"]!,
        (int)json["queued"]!,
        (string?)json["lastMessageId"],
        (int?)json["lastSeq"] ?? 0,
        Timestamps.ParseUtc((string)json["lastUsedAt"]!),
        (string?)json["goal"]);

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["folder"] = Folder, ["title"] = Title, ["agent"] = Agent, ["model"] = Model, ["effort"] = Effort,
        ["live"] = Live, ["pid"] = Pid, ["state"] = State, ["contextTokens"] = ContextTokens, ["contextWindow"] = ContextWindow,
        ["contextPercent"] = ContextPercent is { } p ? Math.Round(p, 1) : null, ["messages"] = Messages, ["queued"] = Queued,
        ["lastMessageId"] = LastMessageId, ["lastSeq"] = LastSeq, ["lastUsedAt"] = Timestamps.Utc(LastUsedAt), ["goal"] = Goal,
    };
}
