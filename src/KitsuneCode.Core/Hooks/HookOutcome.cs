namespace KitsuneCode.Core.Hooks;

/// <summary>What the hooks of one event decided, merged.</summary>
public sealed record HookOutcome(string? AdditionalContext, bool Block, string? Reason)
{
    public static readonly HookOutcome None = new(null, false, null);
}
