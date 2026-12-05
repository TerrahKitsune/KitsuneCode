using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Agent;

/// <summary>How fast the model writes, in output tokens a second: reasoning, tool calls and answer together.</summary>
/// <param name="TokensPerSecond">The speed.</param>
/// <param name="Live">True for a reply that is still streaming. Its tokens are not known yet, so the pieces of the stream are counted: an estimate.</param>
public readonly record struct OutputSpeed(double TokensPerSecond, bool Live)
{
    /// <summary>A reply written in less than this after its first piece arrived at once, which says nothing of the speed.</summary>
    private const long LeastWritingMs = 250;

    /// <summary>
    /// The speed of a finished model call: what the server measured itself when it says so (llama.cpp's
    /// <c>predicted_per_second</c>), else the output tokens over the time from the first piece to the end.
    /// Null when the call gives no figure to trust.
    /// </summary>
    public static OutputSpeed? Of(UsageRecord? usage)
    {
        if (usage is null)
        {
            return null;
        }

        if (usage.Timings is { } timings && Reported(timings) is { } reported)
        {
            return new OutputSpeed(reported, Live: false);
        }

        long writingMs = usage.DurationMs - (usage.TimeToFirstTokenMs ?? 0);
        if (usage.OutputTokens <= 0 || writingMs < LeastWritingMs)
        {
            return null;
        }

        return new OutputSpeed(usage.OutputTokens * 1000.0 / writingMs, Live: false);
    }

    private static double? Reported(string timings)
    {
        try
        {
            if (JsonNode.Parse(timings)?["predicted_per_second"] is JsonValue value && value.TryGetValue<double>(out double perSecond) && perSecond > 0)
            {
                return perSecond;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
