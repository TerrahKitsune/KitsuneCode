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
    string? Goal = null,
    IReadOnlyList<ScheduleEntry>? Schedule = null)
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
        session.Goal,
        session.Schedule);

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
        info.Goal,
        info.Schedule);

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
        (string?)json["goal"],
        ReadSchedule(json["schedule"] as JsonArray));

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["folder"] = Folder, ["title"] = Title, ["agent"] = Agent, ["model"] = Model, ["effort"] = Effort,
        ["live"] = Live, ["pid"] = Pid, ["state"] = State, ["contextTokens"] = ContextTokens, ["contextWindow"] = ContextWindow,
        ["contextPercent"] = ContextPercent is { } p ? Math.Round(p, 1) : null, ["messages"] = Messages, ["queued"] = Queued,
        ["lastMessageId"] = LastMessageId, ["lastSeq"] = LastSeq, ["lastUsedAt"] = Timestamps.Utc(LastUsedAt), ["goal"] = Goal,
        ["schedule"] = WriteSchedule(Schedule ?? []),
    };

    /// <summary>Each entry as <c>{ kind, description, prompt, interval, due }</c>: the interval in seconds (null for a wake-up), due in UTC (null while a loop's run goes on).</summary>
    private static JsonArray WriteSchedule(IReadOnlyList<ScheduleEntry> entries)
    {
        var array = new JsonArray();
        foreach (var entry in entries)
        {
            array.Add(new JsonObject
            {
                ["kind"] = entry.Kind,
                ["description"] = entry.Description,
                ["prompt"] = entry.Prompt,
                ["interval"] = entry.IsWakeUp ? null : (long)entry.Interval.TotalSeconds,
                ["due"] = entry.Due is { } due ? Timestamps.Utc(due) : null,
            });
        }

        return array;
    }

    /// <summary>The entries of <see cref="WriteSchedule"/>; a wake-up's delay is not in the JSON, so it reads as zero.</summary>
    private static IReadOnlyList<ScheduleEntry> ReadSchedule(JsonArray? array)
    {
        if (array is null)
        {
            return [];
        }

        return array.OfType<JsonObject>().Select(entry => new ScheduleEntry(
            (string)entry["kind"]!,
            (string)entry["prompt"]!,
            (string?)entry["description"],
            TimeSpan.FromSeconds((long?)entry["interval"] ?? 0),
            entry["due"] is { } due ? Timestamps.ParseUtc((string)due!) : null)).ToList();
    }
}
