using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Storage.Sqlite;

internal static class PartCodec
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static (string Kind, string Text, string? Data) Encode(Part part) => part switch
    {
        TextPart t => ("text", t.Text, null),
        ReasoningPart r => (
            "reasoning",
            r.Text,
            r.Signature is null && r.Redacted is null ? null : new JsonObject { ["signature"] = r.Signature, ["redacted"] = r.Redacted }.ToJsonString()),
        ToolCallPart c => ("tool", c.Output, new JsonObject
        {
            ["callId"] = c.CallId,
            ["tool"] = c.Tool,
            ["input"] = c.Input.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(c.Input.GetRawText()),
            ["rawInput"] = c.RawInput,
            ["status"] = c.Status.ToString().ToLowerInvariant(),
            ["startedAt"] = c.StartedAt is { } started ? Timestamps.Utc(started) : null,
            ["ms"] = c.Ms,
            ["hookChanged"] = c.HookChanged,
            ["truncated"] = c.Truncated,
            ["pruned"] = c.Pruned ? true : null,
            ["fullOutputPath"] = c.FullOutputPath,
            ["images"] = c.Images.Count == 0 ? null : JsonSerializer.SerializeToNode(c.Images, Options),
        }.ToJsonString()),
        ImagePart i => ("image", string.Empty, JsonSerializer.SerializeToNode(i.Image, Options)!.ToJsonString()),
        CompactionPart k => ("compaction", k.Summary, new JsonObject
        {
            ["trigger"] = k.Trigger,
            ["keepFromSeq"] = k.KeepFromSeq,
            ["promptSeq"] = k.PromptSeq,
        }.ToJsonString()),
        _ => throw new NotSupportedException(part.GetType().Name),
    };

    public static Part Decode(string id, string kind, string text, string? data)
    {
        var d = data is null ? null : JsonNode.Parse(data)!.AsObject();
        return kind switch
        {
            "text" => new TextPart { Id = id, Text = text },
            "reasoning" => new ReasoningPart { Id = id, Text = text, Signature = (string?)d?["signature"], Redacted = (string?)d?["redacted"] },
            "tool" => new ToolCallPart
            {
                Id = id,
                CallId = (string)d!["callId"]!,
                Tool = (string)d["tool"]!,
                Output = text,
                Input = d["input"] is { } input ? JsonSerializer.Deserialize<JsonElement>(input.ToJsonString()) : default,
                RawInput = (string?)d["rawInput"],
                Status = Enum.Parse<ToolStatus>((string)d["status"]!, ignoreCase: true),
                StartedAt = d["startedAt"] is { } at ? Timestamps.ParseUtc((string)at!) : null,
                Ms = (long?)d["ms"],
                HookChanged = (bool?)d["hookChanged"] ?? false,
                Truncated = (bool?)d["truncated"] ?? false,
                Pruned = (bool?)d["pruned"] ?? false,
                FullOutputPath = (string?)d["fullOutputPath"],
                Images = d["images"] is JsonArray images ? images.Deserialize<List<ToolImage>>(Options)! : [],
            },
            "image" => new ImagePart { Id = id, Image = JsonSerializer.Deserialize<ToolImage>(data!, Options)! },
            "compaction" => new CompactionPart
            {
                Id = id,
                Summary = text,
                Trigger = (string?)d?["trigger"] ?? "manual",
                KeepFromSeq = (int?)d?["keepFromSeq"] ?? 0,
                PromptSeq = (int?)d?["promptSeq"],
            },
            _ => throw new NotSupportedException($"unknown part kind '{kind}'"),
        };
    }
}
