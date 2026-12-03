namespace KitsuneCode.Core.Events;

public sealed record ToolFinished(string CallId, string Tool, string Status, string Output, bool Truncated, long Ms) : StoredEvent
{
    public override EventType Type => EventType.ToolEnd;

    public IReadOnlyList<Tools.ToolImage> Images { get; init; } = [];
}
