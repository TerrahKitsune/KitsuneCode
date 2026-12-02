namespace KitsuneCode.Core.Conversation;

public sealed class ReasoningPart : Part
{
    public string Text { get; set; } = string.Empty;

    /// <summary>Anthropic's signature, which must go back unchanged.</summary>
    public string? Signature { get; set; }

    /// <summary>Anthropic's redacted thinking, sent back as is.</summary>
    public string? Redacted { get; set; }
}
