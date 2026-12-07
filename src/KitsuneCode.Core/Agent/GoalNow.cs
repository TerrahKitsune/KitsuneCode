namespace KitsuneCode.Core.Agent;

/// <summary>Sets the session's goal to <paramref name="Text"/> and works towards it (<c>/goal</c>), as a run that lasts until the goal loop ends.</summary>
public sealed record GoalNow(string Text) : SessionCommand;
