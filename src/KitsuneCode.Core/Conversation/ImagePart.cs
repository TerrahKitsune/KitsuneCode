namespace KitsuneCode.Core.Conversation;

/// <summary>An image the user attached to a message (pasted or <c>@path</c>), saved in the session's log folder.</summary>
public sealed class ImagePart : Part
{
    public required Tools.ToolImage Image { get; init; }
}
