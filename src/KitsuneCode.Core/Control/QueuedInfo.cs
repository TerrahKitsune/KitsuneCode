using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Control;

/// <summary>A message waiting for the running turn to take it: its id (what <c>unqueue</c> takes), text and image files.</summary>
public sealed record QueuedInfo(string Id, string Text, IReadOnlyList<ToolImage> Images)
{
    public static QueuedInfo Of(AgentSession.QueuedMessage message) => new(message.Id, message.Text, message.Images ?? []);

    public static QueuedInfo FromJson(JsonObject json)
    {
        var images = json["images"]!.AsArray().Select(i => ImageFromJson(i!.AsObject())).ToList();
        return new QueuedInfo(json["id"]!.GetValue<string>(), json["text"]!.GetValue<string>(), images);
    }

    public JsonObject ToJson()
    {
        var images = new JsonArray();
        foreach (var image in Images)
        {
            images.Add(new JsonObject
            {
                ["path"] = image.Path,
                ["mimeType"] = image.MimeType,
                ["width"] = image.Width,
                ["height"] = image.Height,
                ["bytes"] = image.Bytes,
            });
        }

        return new JsonObject { ["id"] = Id, ["text"] = Text, ["images"] = images };
    }

    private static ToolImage ImageFromJson(JsonObject json) => new(
        json["path"]!.GetValue<string>(),
        json["mimeType"]!.GetValue<string>(),
        json["width"]?.GetValue<int>(),
        json["height"]?.GetValue<int>(),
        json["bytes"]!.GetValue<long>());
}
