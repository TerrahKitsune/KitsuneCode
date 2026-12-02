namespace KitsuneCode.Core.Events;

public sealed record ToolFinished(string CallId, string Tool, string Status, string Output, bool Truncated, long Ms) : RunEvent
{
    public IReadOnlyList<Tools.ToolImage> Images { get; init; } = [];
}
