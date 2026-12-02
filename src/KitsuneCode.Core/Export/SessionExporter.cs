using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Export;

/// <summary>
/// One session as provider-neutral JSON, shaped like opencode's export (messages with <c>info</c> and typed
/// <c>parts</c>). The shape is documented in <c>docs/export-format.md</c>; it never contains secrets.
/// </summary>
public static class SessionExporter
{
    public const int FormatVersion = 1;

    /// <summary>The export as indented JSON text, ready to write to a file.</summary>
    public static string ExportText(ISessionStore store, string sessionId, int? lastMessages = null, bool subagents = true) =>
        Export(store, sessionId, lastMessages, subagents).ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

    /// <summary>
    /// The session as JSON; with <paramref name="lastMessages"/>, only that many of its newest messages. <c>messages</c> is the
    /// session's own; with <paramref name="subagents"/>, <c>subagentMessages</c> holds those of its sub-agent runs in time order,
    /// each marked with <c>info.subagentId</c> (the tool call id and the task's index).
    /// </summary>
    public static JsonObject Export(ISessionStore store, string sessionId, int? lastMessages = null, bool subagents = false)
    {
        var session = store.GetSession(sessionId) ?? throw new SessionException($"No session {sessionId}.");
        var all = store.Messages(sessionId);
        var messages = lastMessages is { } keep ? [.. all.Skip(Math.Max(0, all.Count - keep))] : all;
        var subagentMessages = !subagents || messages.Count == 0 ? [] : store.Messages(sessionId, subagents: true).Where(m => m.SubagentId is not null && m.Seq >= messages[0].Seq).ToList();
        var usage = store.Usage(sessionId).Where(u => u.MessageId is not null).ToDictionary(u => u.MessageId!);
        var snapshots = store.AgentSnapshots(sessionId);
        var names = snapshots.ToDictionary(s => s.Hash, s => s.Name);

        var agents = new JsonObject();
        foreach (var snapshot in snapshots)
        {
            agents[snapshot.Hash] = new JsonObject { ["name"] = snapshot.Name, ["config"] = JsonNode.Parse(snapshot.Json) };
        }

        return new JsonObject
        {
            ["formatVersion"] = FormatVersion,
            ["session"] = new JsonObject
            {
                ["id"] = session.Id,
                ["folder"] = session.Folder,
                ["title"] = session.Title,
                ["createdAt"] = Timestamps.Utc(session.CreatedAt),
                ["startedAt"] = all.Count > 0 ? Timestamps.Utc(all[0].CreatedAt) : null,
                ["endedAt"] = all.Count > 0 ? Timestamps.Utc(all.Max(m => m.CompletedAt ?? m.CreatedAt)) : null,
                ["lastAgent"] = session.LastAgent,
                ["lastModel"] = session.LastModel,
            },
            ["agents"] = agents,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode)Message(m, names, usage))]),
            ["subagentMessages"] = new JsonArray([.. subagentMessages.Select(m => (JsonNode)Message(m, names, usage))]),
            ["auxiliaryCalls"] = new JsonArray([.. store.Usage(sessionId).Where(u => u.MessageId is null && u.Purpose.Length > 0).Select(AuxiliaryCall)]),
        };
    }

    /// <summary>A model call outside the conversation, such as the title call.</summary>
    private static JsonNode AuxiliaryCall(UsageRecord u) => new JsonObject
    {
        ["purpose"] = u.Purpose, ["model"] = u.Model.Id, ["provider"] = u.Model.Provider,
        ["prompt"] = u.PromptTokens, ["cached"] = u.CachedTokens, ["output"] = u.OutputTokens, ["reasoning"] = u.ReasoningTokens,
        ["finish"] = u.Finish, ["durationMs"] = u.DurationMs, ["createdAt"] = Timestamps.Utc(u.CreatedAt),
    };

    private static JsonObject Message(Message m, Dictionary<string, string> agentNames, Dictionary<string, UsageRecord> usage)
    {
        var info = new JsonObject
        {
            ["id"] = m.Id,
            ["seq"] = m.Seq,
            ["role"] = m.Role == Role.User ? "user" : "assistant",
            ["agent"] = m.AgentHash,
            ["agentName"] = agentNames.GetValueOrDefault(m.AgentHash),
            ["model"] = new JsonObject { ["name"] = m.Model.Name, ["provider"] = m.Model.Provider, ["id"] = m.Model.Id },
            ["createdAt"] = Timestamps.Utc(m.CreatedAt),
            ["completedAt"] = m.CompletedAt is { } c ? Timestamps.Utc(c) : null,
            ["state"] = m.State.ToString().ToLowerInvariant(),
            ["synthetic"] = m.Synthetic,
            ["subagentId"] = m.SubagentId,
            ["finish"] = m.Finish,
            ["error"] = m.Error,
        };
        if (usage.TryGetValue(m.Id, out var u))
        {
            info["usage"] = new JsonObject
            {
                ["prompt"] = u.PromptTokens, ["cached"] = u.CachedTokens, ["output"] = u.OutputTokens, ["reasoning"] = u.ReasoningTokens,
                ["cacheWrite"] = u.CacheWriteTokens, ["finish"] = u.Finish, ["durationMs"] = u.DurationMs,
                ["timeToFirstTokenMs"] = u.TimeToFirstTokenMs, ["timings"] = u.Timings is { } t ? JsonNode.Parse(t) : null,
            };
        }
        return new JsonObject { ["info"] = info, ["parts"] = new JsonArray([.. m.Parts.Select(Part)]) };
    }

    private static JsonNode Part(Part part) => part switch
    {
        TextPart t => new JsonObject { ["type"] = "text", ["text"] = t.Text },
        ReasoningPart r => new JsonObject { ["type"] = "reasoning", ["text"] = r.Text, ["signature"] = r.Signature, ["redacted"] = r.Redacted },
        ToolCallPart c => new JsonObject
        {
            ["type"] = "tool", ["callId"] = c.CallId, ["tool"] = c.Tool,
            ["input"] = c.Input.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(c.Input.GetRawText()),
            ["rawInput"] = c.RawInput, ["output"] = c.Output, ["status"] = c.Status.ToString().ToLowerInvariant(),
            ["startedAt"] = c.StartedAt is { } s ? Timestamps.Utc(s) : null, ["durationMs"] = c.Ms, ["hookChanged"] = c.HookChanged,
            ["truncated"] = c.Truncated, ["pruned"] = c.Pruned, ["fullOutputPath"] = c.FullOutputPath,
            ["images"] = new JsonArray([
                .. c.Images.Select(i => (JsonNode)new JsonObject
            {
                ["path"] = i.Path, ["mimeType"] = i.MimeType, ["width"] = i.Width, ["height"] = i.Height, ["bytes"] = i.Bytes,
            })
            ]),
        },
        ImagePart i => new JsonObject { ["type"] = "image", ["path"] = i.Image.Path, ["mimeType"] = i.Image.MimeType, ["width"] = i.Image.Width, ["height"] = i.Image.Height, ["bytes"] = i.Image.Bytes },
        CompactionPart k => new JsonObject { ["type"] = "compaction", ["trigger"] = k.Trigger, ["summary"] = k.Summary, ["keepFromSeq"] = k.KeepFromSeq, ["promptSeq"] = k.PromptSeq },
        _ => throw new NotSupportedException(part.GetType().Name),
    };
}
