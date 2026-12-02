using System.Text;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>What a session did, counted from the store: turns and steps, finishes, tool calls, tokens, compactions, kc's own messages and time.</summary>
public sealed class SessionStats
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Agent { get; init; }
    public string? Model { get; init; }

    /// <summary>Messages the user typed (or <c>kc send</c> delivered).</summary>
    public int Turns { get; init; }

    /// <summary>Messages kc wrote itself, such as the output limit retry.</summary>
    public int SyntheticMessages { get; init; }

    /// <summary>Model calls: assistant messages, each with its tool calls.</summary>
    public int Steps { get; init; }

    /// <summary>Steps that made no tool call, so ended with an answer.</summary>
    public int Replies { get; init; }
    public IReadOnlyDictionary<string, int> Finishes { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, ToolStats> Tools { get; init; } = new Dictionary<string, ToolStats>();
    public TokenStats Tokens { get; init; } = new(0, 0, 0, 0, 0);

    /// <summary>The model calls sub-agents made (usage purpose <c>subagent</c>), kept out of <see cref="Steps"/> and <see cref="Tokens"/>; <see cref="TokenStats.LargestPrompt"/> is the biggest of them.</summary>
    public SubagentStats Subagents { get; init; } = new(0, new TokenStats(0, 0, 0, 0, 0));
    public int Compactions { get; init; }
    public IReadOnlyDictionary<string, int> CompactionsByTrigger { get; init; } = new Dictionary<string, int>();

    /// <summary>kc's own messages by what made them: <c>output limit</c>, <c>stop hook</c>, <c>compaction</c>, <c>working folder</c>, or <c>note</c> when unknown.</summary>
    public IReadOnlyDictionary<string, int> KcMessages { get; init; } = new Dictionary<string, int>();
    public DateTimeOffset? Start { get; init; }
    public DateTimeOffset? End { get; init; }

    /// <summary>Time spent in model calls and tool calls, in milliseconds (waiting for the user between them is not counted).</summary>
    public long ActiveMs { get; init; }

    public static SessionStats Compute(ISessionStore store, string sessionId)
    {
        var info = store.GetSession(sessionId) ?? throw new SessionException($"No session {sessionId}.");
        var messages = store.Messages(sessionId);
        var allUsage = store.Usage(sessionId);

        // The session's own calls, and the summary requests of its compactions: both are the conversation's cost.
        var usage = allUsage.Where(u => u.Purpose.Length == 0 || u.Purpose == AgentSession.CompactionPurpose).ToList();
        var subagentUsage = allUsage.Where(u => u.Purpose == AgentSession.SubagentPurpose).ToList();

        var finishes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var tools = new SortedDictionary<string, (int Calls, int Errors, int Denials)>(StringComparer.Ordinal);
        var compactions = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var kc = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int turns = 0, synthetic = 0, steps = 0, replies = 0;
        long toolMs = 0;

        foreach (var message in messages)
        {
            if (message.Role == Role.User)
            {
                if (message.Synthetic)
                {
                    synthetic++;
                    Count(kc, message.Source ?? "note");
                }
                else
                {
                    turns++;
                }

                continue;
            }

            // A compaction marker is not a model step, and a reply that never finished is not an answer.
            bool marker = message.Parts.Any(p => p is CompactionPart);
            if (!marker)
            {
                steps++;
            }

            if (!marker && message.State == MessageState.Complete && !message.ToolCalls.Any())
            {
                replies++;
            }

            if (message.Finish is { Length: > 0 } finish)
            {
                Count(finishes, finish);
            }

            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case ToolCallPart call:
                        var t = tools.GetValueOrDefault(call.Tool);
                        tools[call.Tool] = (t.Calls + 1, t.Errors + (call.Status == ToolStatus.Error ? 1 : 0), t.Denials + (call.Status == ToolStatus.Denied ? 1 : 0));
                        toolMs += call.Ms ?? 0;
                        break;
                    case CompactionPart compaction:
                        Count(compactions, compaction.Trigger);
                        break;
                }
            }
        }

        DateTimeOffset? start = messages.Count > 0 ? messages.Min(m => m.CreatedAt) : null;
        DateTimeOffset? end = messages.Count > 0 ? messages.Max(m => m.CompletedAt ?? m.CreatedAt) : null;
        return new SessionStats
        {
            Id = info.Id, Title = info.Title, Agent = info.LastAgent, Model = info.LastModel,
            Turns = turns, SyntheticMessages = synthetic, Steps = steps, Replies = replies,
            Finishes = finishes,
            Tools = tools.ToDictionary(t => t.Key, t => new ToolStats(t.Value.Calls, t.Value.Errors, t.Value.Denials)),
            Tokens = TokensOf(usage),
            Subagents = new SubagentStats(subagentUsage.Count, TokensOf(subagentUsage)),
            Compactions = compactions.Values.Sum(), CompactionsByTrigger = compactions, KcMessages = kc,
            Start = start, End = end, ActiveMs = usage.Sum(u => u.DurationMs) + toolMs,
        };
    }

    /// <summary>The versioned <c>--json</c> shape; times are UTC.</summary>
    public JsonObject ToJson()
    {
        var tools = new JsonObject();
        foreach (var (name, t) in Tools)
        {
            tools[name] = new JsonObject { ["calls"] = t.Calls, ["errors"] = t.Errors, ["denials"] = t.Denials };
        }
        return new JsonObject
        {
            ["id"] = Id, ["title"] = Title, ["agent"] = Agent, ["model"] = Model,
            ["turns"] = Turns, ["syntheticMessages"] = SyntheticMessages, ["steps"] = Steps, ["replies"] = Replies,
            ["finishes"] = Counts(Finishes),
            ["tools"] = tools,
            ["tokens"] = new JsonObject
            {
                ["prompt"] = Tokens.Prompt, ["cached"] = Tokens.Cached, ["output"] = Tokens.Output,
                ["reasoning"] = Tokens.Reasoning, ["largestPrompt"] = Tokens.LargestPrompt,
            },
            ["subagents"] = new JsonObject
            {
                ["calls"] = Subagents.Calls, ["prompt"] = Subagents.Tokens.Prompt, ["cached"] = Subagents.Tokens.Cached,
                ["output"] = Subagents.Tokens.Output, ["reasoning"] = Subagents.Tokens.Reasoning, ["largestPrompt"] = Subagents.Tokens.LargestPrompt,
            },
            ["compactions"] = new JsonObject { ["count"] = Compactions, ["byTrigger"] = Counts(CompactionsByTrigger) },
            ["kcMessages"] = Counts(KcMessages),
            ["time"] = new JsonObject { ["start"] = Start is { } s ? Timestamps.Utc(s) : null, ["end"] = End is { } e ? Timestamps.Utc(e) : null, ["activeMs"] = ActiveMs },
        };
    }

    /// <summary>The same figures as readable text; times show their UTC offset like <c>kc status</c>.</summary>
    public string ToText()
    {
        static string Pairs(IReadOnlyDictionary<string, int> counts) => counts.Count == 0 ? "none" : string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}"));
        var text = new StringBuilder();
        text.AppendLine($"Session {Id}  {SessionInfo.Display(Title)}");
        text.AppendLine($"  turns:       {Turns} (+ {SyntheticMessages} written by kc)");
        text.AppendLine($"  steps:       {Steps}, {Replies} ended with an answer");
        text.AppendLine($"  finishes:    {Pairs(Finishes)}");
        text.AppendLine($"  tokens:      prompt {Tokens.Prompt:N0} (largest {Tokens.LargestPrompt:N0}, cached {Tokens.Cached:N0}), output {Tokens.Output:N0}, reasoning {Tokens.Reasoning:N0}");
        if (Subagents.Calls > 0)
        {
            text.AppendLine($"  sub-agents:  {Subagents.Calls} model calls, prompt {Subagents.Tokens.Prompt:N0} (largest {Subagents.Tokens.LargestPrompt:N0}, cached {Subagents.Tokens.Cached:N0}), output {Subagents.Tokens.Output:N0}, reasoning {Subagents.Tokens.Reasoning:N0}");
        }

        text.AppendLine($"  compactions: {Compactions}{(CompactionsByTrigger.Count > 0 ? $" ({Pairs(CompactionsByTrigger)})" : string.Empty)}");
        text.AppendLine($"  kc messages: {Pairs(KcMessages)}");
        if (Start is { } start && End is { } end)
        {
            text.AppendLine($"  time:        {Timestamps.Local(start)} to {Timestamps.Local(end)}, {Duration(TimeSpan.FromMilliseconds(ActiveMs))} active");
        }

        text.AppendLine("  tools:");
        if (Tools.Count == 0)
        {
            text.AppendLine("    none");
        }

        foreach (var (name, t) in Tools)
            text.AppendLine($"    {name}: {t.Calls} calls, {t.Errors} errors, {t.Denials} denied");
        return text.ToString();
    }

    /// <summary>Hours, minutes and seconds, the hours not stopping at a day.</summary>
    private static string Duration(TimeSpan span) => $"{(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";

    private static TokenStats TokensOf(IReadOnlyList<UsageRecord> usage) => new(
        usage.Sum(u => u.PromptTokens),
        usage.Sum(u => u.CachedTokens),
        usage.Sum(u => u.OutputTokens),
        usage.Sum(u => u.ReasoningTokens ?? 0),
        usage.Count == 0 ? 0 : usage.Max(u => u.PromptTokens));

    private static void Count(SortedDictionary<string, int> counts, string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

    private static JsonObject Counts(IReadOnlyDictionary<string, int> counts)
    {
        var json = new JsonObject();
        foreach (var (key, value) in counts)
        {
            json[key] = value;
        }
        return json;
    }

    public sealed record ToolStats(int Calls, int Errors, int Denials);

    /// <summary>Token totals over the conversation's model calls (not the title call); <paramref name="LargestPrompt"/> is the biggest single prompt.</summary>
    public sealed record TokenStats(long Prompt, long Cached, long Output, long Reasoning, long LargestPrompt);

    public sealed record SubagentStats(int Calls, TokenStats Tokens);
}
