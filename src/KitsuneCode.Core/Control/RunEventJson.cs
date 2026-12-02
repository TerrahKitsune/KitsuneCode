using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>A run event as the JSON object <c>kc run</c> writes per line and the control pipe sends to <c>kc events</c>.</summary>
public static class RunEventJson
{
    public static JsonObject ToJson(RunEvent e)
    {
        var json = e switch
        {
            SessionStarted s => new JsonObject { ["type"] = "session", ["id"] = s.Id, ["agent"] = s.Agent, ["model"] = s.Model, ["resumed"] = s.Resumed },
            ReasoningDelta r => new JsonObject { ["type"] = "reasoning", ["text"] = r.Text },
            TextDelta t => new JsonObject { ["type"] = "text", ["text"] = t.Text },
            ToolStarted t => new JsonObject
            {
                ["type"] = "tool_start", ["callId"] = t.CallId, ["tool"] = t.Tool,
                ["input"] = t.Input.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(t.Input.GetRawText()),
            },
            ToolFinished t => new JsonObject
            {
                ["type"] = "tool_end", ["callId"] = t.CallId, ["tool"] = t.Tool, ["status"] = t.Status, ["output"] = t.Output,
                ["truncated"] = t.Truncated, ["ms"] = t.Ms,
            },
            QueuedMessageSent q => new JsonObject { ["type"] = "queued_sent", ["text"] = q.Text },
            UsageReported u => new JsonObject
            {
                ["type"] = "usage", ["prompt"] = u.Usage.PromptTokens, ["cached"] = u.Usage.CachedTokens, ["output"] = u.Usage.OutputTokens,
                ["reasoning"] = u.Usage.ReasoningTokens, ["finish"] = u.Usage.Finish, ["ms"] = u.Usage.DurationMs,
            },
            CompactionHappened c => new JsonObject { ["type"] = "compaction", ["trigger"] = c.Trigger },
            LimitHit l => new JsonObject { ["type"] = "limit", ["limit"] = l.Limit },
            RunError r => new JsonObject { ["type"] = "error", ["message"] = r.Message, ["retryable"] = r.Retryable },
            SubAgentProgress p => new JsonObject { ["type"] = "subagent", ["id"] = p.SubagentId, ["steps"] = p.Steps, ["toolCalls"] = p.ToolCalls, ["done"] = p.Done },
            Notice n => new JsonObject { ["type"] = "notice", ["message"] = n.Message },
            RunDone d => new JsonObject
            {
                ["type"] = "done", ["finish"] = d.Finish, ["exit"] = d.Exit,
                ["totals"] = new JsonObject
                {
                    ["steps"] = d.Totals.Steps, ["toolCalls"] = d.Totals.ToolCalls, ["prompt"] = d.Totals.PromptTokens,
                    ["cached"] = d.Totals.CachedTokens, ["output"] = d.Totals.OutputTokens, ["reasoning"] = d.Totals.ReasoningTokens,
                    ["ms"] = d.Totals.Ms,
                },
            },
            _ => new JsonObject { ["type"] = e.GetType().Name },
        };
        if (e is ToolFinished { Images.Count: > 0 } finished)
        {
            json["images"] = new JsonArray([
                .. finished.Images.Select(i => (JsonNode)new JsonObject
            {
                ["path"] = i.Path, ["mimeType"] = i.MimeType, ["width"] = i.Width, ["height"] = i.Height,
            })
            ]);
        }

        json["ts"] = Timestamps.Utc(e.Ts);
        return json;
    }
}
