using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Control;

/// <summary>
/// An event as the JSON object <c>kc run</c>, <c>kc events</c> and <c>kc read</c> write per line. <c>type</c> comes first and an
/// event's own fields follow in a fixed order, then those of its stored message (<c>messageId</c>, <c>seq</c>, <c>agent</c>,
/// <c>model</c>, <c>subagentId</c>), then <c>eventId</c> (live stream only) and <c>ts</c>. Scripts read the first fields by position.
/// </summary>
public static class RunEventJson
{
    public static JsonObject ToJson(SessionEvent e)
    {
        var json = new JsonObject { ["type"] = e.Type.Wire() };
        AddBody(json, e);
        if (e is StoredEvent { Stored: { } stored })
        {
            json["messageId"] = stored.MessageId;
            json["seq"] = stored.Seq;
            json["agent"] = stored.Agent;
            json["model"] = stored.Model;
            if (stored.SubagentId is not null)
            {
                json["subagentId"] = stored.SubagentId;
            }
        }

        if (e.EventId is { } eventId)
        {
            json["eventId"] = eventId;
        }

        json["ts"] = Timestamps.Utc(e.Ts);
        return json;
    }

    private static void AddBody(JsonObject json, SessionEvent e)
    {
        switch (e)
        {
            case SessionStarted s:
                json["id"] = s.Id;
                json["agent"] = s.Agent;
                json["model"] = s.Model;
                json["resumed"] = s.Resumed;
                break;
            case UserMessage u:
                json["text"] = u.Text;
                json["images"] = Images(u.Images);
                json["synthetic"] = u.Synthetic;
                json["source"] = u.Source;
                break;
            case ReasoningDelta r:
                json["text"] = r.Text;
                break;
            case TextDelta t:
                json["text"] = t.Text;
                break;
            case ToolStarted t:
                json["callId"] = t.CallId;
                json["tool"] = t.Tool;
                json["input"] = t.Input.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(t.Input.GetRawText());
                break;
            case ToolFinished t:
                json["callId"] = t.CallId;
                json["tool"] = t.Tool;
                json["status"] = t.Status;
                json["output"] = t.Output;
                json["truncated"] = t.Truncated;
                json["ms"] = t.Ms;
                if (t.Images.Count > 0)
                {
                    json["images"] = Images(t.Images);
                }

                break;
            case QueuedMessageSent q:
                json["text"] = q.Text;
                break;
            case UsageReported u:
                json["prompt"] = u.Usage.PromptTokens;
                json["cached"] = u.Usage.CachedTokens;
                json["output"] = u.Usage.OutputTokens;
                json["reasoning"] = u.Usage.ReasoningTokens;
                json["finish"] = u.Usage.Finish;
                json["ms"] = u.Usage.DurationMs;
                json["cacheWrite"] = u.Usage.CacheWriteTokens;
                json["firstTokenMs"] = u.Usage.TimeToFirstTokenMs;
                json["timings"] = Timings(u.Usage.Timings);
                json["purpose"] = u.Usage.Purpose;
                json["model"] = u.Usage.Model.Name;
                break;
            case CompactionHappened c:
                json["trigger"] = c.Trigger;
                json["summary"] = c.Summary;
                json["keepFromSeq"] = c.KeepFromSeq;
                json["promptSeq"] = c.PromptSeq;
                break;
            case LimitHit l:
                json["limit"] = l.Limit;
                break;
            case RunError r:
                json["message"] = r.Message;
                json["retryable"] = r.Retryable;
                break;
            case SubAgentProgress p:
                json["id"] = p.SubagentId;
                json["steps"] = p.Steps;
                json["toolCalls"] = p.ToolCalls;
                json["done"] = p.Done;
                break;
            case Notice n:
                json["message"] = n.Message;
                break;
            case ReviewStarted r:
                json["id"] = r.ReviewId;
                json["text"] = r.Text;
                break;
            case CommandRan c:
                json["name"] = c.Name;
                json["argument"] = c.Argument;
                json["result"] = c.Result;
                json["lastSeq"] = c.LastSeq;
                break;
            case StateChanged s:
                json["status"] = s.Status.ToJson();
                break;
            case PendingOpened p:
                foreach (var (name, value) in p.Info.ToJson())
                {
                    json[name] = value?.DeepClone();
                }

                break;
            case PendingAnswered a:
                json["id"] = a.Id;
                break;
            case RunDone d:
                json["finish"] = d.Finish;
                json["exit"] = d.Exit;
                json["totals"] = new JsonObject
                {
                    ["steps"] = d.Totals.Steps, ["toolCalls"] = d.Totals.ToolCalls, ["prompt"] = d.Totals.PromptTokens,
                    ["cached"] = d.Totals.CachedTokens, ["output"] = d.Totals.OutputTokens, ["reasoning"] = d.Totals.ReasoningTokens,
                    ["ms"] = d.Totals.Ms,
                };
                break;
        }
    }

    private static JsonArray Images(IEnumerable<ToolImage> images) => new([
        .. images.Select(i => (JsonNode)new JsonObject
        {
            ["path"] = i.Path, ["mimeType"] = i.MimeType, ["width"] = i.Width, ["height"] = i.Height, ["bytes"] = i.Bytes,
        })
    ]);

    /// <summary>llama.cpp's timings object as received; text that is not JSON is passed on as it is.</summary>
    private static JsonNode? Timings(string? timings)
    {
        if (string.IsNullOrEmpty(timings))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(timings);
        }
        catch (JsonException)
        {
            return JsonValue.Create(timings);
        }
    }
}
