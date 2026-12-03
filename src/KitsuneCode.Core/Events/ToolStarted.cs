using System.Text.Json;

namespace KitsuneCode.Core.Events;

public sealed record ToolStarted(string CallId, string Tool, JsonElement Input) : StoredEvent
{
    public override EventType Type => EventType.ToolStart;
}
