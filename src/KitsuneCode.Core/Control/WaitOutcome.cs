using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Control;

/// <summary>
/// How a wait ended: the turn <c>finished</c> (with its <c>done</c> event and the final answer), the session is
/// <c>pending</c> input, or the wait <c>timeout</c> ran out. <see cref="ExitCode"/> is the CLI's.
/// </summary>
public sealed record WaitOutcome(string Outcome, JsonObject? Done, string? Answer, IReadOnlyList<PendingInfo> Pending, string? SendResult)
{
    public int ExitCode => Outcome switch
    {
        "pending" => Agent.ExitCode.InputPending,
        "timeout" => Agent.ExitCode.Timeout,
        _ => Done?["exit"]?.GetValue<int>() ?? Agent.ExitCode.Ok,
    };

    public static WaitOutcome FromReply(JsonObject reply) => new(
        reply["outcome"]!.GetValue<string>(),
        reply["done"]?.AsObject(),
        reply["answer"]?.GetValue<string>(),
        reply["pending"] is JsonArray pending ? [.. pending.Select(p => PendingInfo.FromJson(p!.AsObject()))] : [],
        reply["result"]?.GetValue<string>());

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["outcome"] = Outcome, ["exit"] = ExitCode, ["answer"] = Answer };
        if (SendResult is not null)
        {
            json["result"] = SendResult;
        }

        if (Done is not null)
        {
            json["done"] = Done.DeepClone();
        }

        if (Pending.Count > 0)
        {
            json["pending"] = new JsonArray([.. Pending.Select(p => (JsonNode)p.ToJson())]);
        }

        return json;
    }
}
