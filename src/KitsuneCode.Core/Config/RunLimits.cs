using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

public sealed class RunLimits
{
    [JsonConverter(typeof(DurationJsonConverter))]
    public TimeSpan? MaxWallTime { get; set; }
    public int? MaxToolCalls { get; set; }
    public int? MaxSteps { get; set; }
}
