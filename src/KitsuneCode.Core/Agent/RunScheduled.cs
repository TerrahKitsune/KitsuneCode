namespace KitsuneCode.Core.Agent;

/// <summary>Runs the turn of a schedule entry that came due (<see cref="AgentSession.TakeDue"/>), started by its synthetic message.</summary>
public sealed record RunScheduled(ScheduleEntry Entry) : SessionCommand;
