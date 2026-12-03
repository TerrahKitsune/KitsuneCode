using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Events;

/// <summary>A user message as it is stored: the text as the model gets it and its images (the stored references).</summary>
public sealed record UserMessage(string Text, IReadOnlyList<ToolImage> Images, bool Synthetic, string? Source) : StoredEvent
{
    public override EventType Type => EventType.User;
}
