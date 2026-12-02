using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Control;

/// <summary>One thing a session waits for the user to answer, as <c>kc pending</c> lists it.</summary>
public sealed record PendingInfo(string Id, string Kind, JsonObject Details, DateTimeOffset Since)
{
    public const string Permission = "permission";
    public const string Elicitation = "elicitation";
    public const string Question = "question";

    public static PendingInfo FromJson(JsonObject json) => new(
        (string)json["id"]!,
        (string)json["kind"]!,
        json["details"]!.AsObject().DeepClone().AsObject(),
        Timestamps.ParseUtc((string)json["since"]!));

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["kind"] = Kind, ["since"] = Timestamps.Utc(Since),
        ["details"] = Details.DeepClone(),
    };
}
