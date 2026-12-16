using System.Text.Json.Nodes;
using KitsuneCode.Core;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Storage.Sqlite;

/// <summary>The <c>schedule</c> column: the session's schedule entries as a JSON array, null when there are none.</summary>
internal static class ScheduleJson
{
    public static string? Write(IReadOnlyList<ScheduleEntry> entries)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var array = new JsonArray();
        foreach (var entry in entries)
        {
            array.Add(new JsonObject
            {
                ["kind"] = entry.Kind,
                ["prompt"] = entry.Prompt,
                ["description"] = entry.Description,
                ["intervalSeconds"] = (long)entry.Interval.TotalSeconds,
                ["due"] = entry.Due is { } due ? Timestamps.Utc(due) : null,
            });
        }

        return array.ToJsonString();
    }

    public static IReadOnlyList<ScheduleEntry> Read(string? json)
    {
        if (json is null || JsonNode.Parse(json) is not JsonArray array)
        {
            return [];
        }

        return array.OfType<JsonObject>().Select(ReadEntry).ToList();
    }

    private static ScheduleEntry ReadEntry(JsonObject entry)
    {
        string? due = (string?)entry["due"];
        return new ScheduleEntry(
            (string)entry["kind"]!,
            (string)entry["prompt"]!,
            (string?)entry["description"],
            TimeSpan.FromSeconds((long)entry["intervalSeconds"]!),
            due is null ? null : Timestamps.ParseUtc(due));
    }
}
