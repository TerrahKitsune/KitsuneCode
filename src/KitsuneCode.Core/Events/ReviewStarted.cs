namespace KitsuneCode.Core.Events;

/// <summary>A review began. <paramref name="ReviewId"/> is the reviewer's run id (<see cref="SubAgentProgress.SubagentId"/> of its progress), <paramref name="Text"/> what it checks the work against. Live only.</summary>
public sealed record ReviewStarted(string ReviewId, string Text) : SessionEvent
{
    public override EventType Type => EventType.ReviewStarted;
}
