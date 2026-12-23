using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Agent;

/// <content>
/// The schedule: prompts the session runs later, the model's wake-up and the user's loop. It is session state, saved on the session's row with
/// each entry's due time. A due time is fixed once set, so a run the user starts meanwhile neither moves nor cancels it; the front end that
/// keeps the session open fires what comes due.
/// </content>
public sealed partial class AgentSession
{
    private readonly SessionSchedule _schedule;

    /// <summary>
    /// False for a sub-agent, a child session, and a session whose front end does not stay alive between turns (plain <c>kc run</c>): they set nothing on the
    /// schedule, and a schedule saved on the session does not count down there.
    /// </summary>
    public bool CanSchedule => !IsSubAgent && Info.ParentId is null && _services.RunsScheduledTurns;

    /// <summary>The entries on the schedule, with their due times.</summary>
    public IReadOnlyList<ScheduleEntry> Schedule => _schedule.Entries;

    /// <summary>When the next entry comes due, or null when none counts down.</summary>
    public DateTimeOffset? NextDue => _schedule.NextDue;

    /// <summary>The entry that comes due next and the time left until it does (zero once due), for a countdown; null when none counts down.</summary>
    public (ScheduleEntry Entry, TimeSpan Left)? NextScheduled()
    {
        if (_schedule.Next is not { Due: { } due } next)
        {
            return null;
        }

        var left = due - _services.Time.GetUtcNow();
        return (next, left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    /// <summary>The model's wake-up: <paramref name="prompt"/> is sent <paramref name="delay"/> after the run that sets it ends, or from now outside a run. Replaces a pending one, which is returned.</summary>
    public ScheduleEntry? ScheduleWakeUp(TimeSpan delay, string prompt, string description)
    {
        RequireCanSchedule();
        var replaced = _schedule.SetWakeUp(delay, prompt, description);
        if (!Working)
        {
            _schedule.ArmPending();
        }

        SaveSchedule();
        return replaced;
    }

    /// <summary>The user's loop: <paramref name="prompt"/> is sent <paramref name="interval"/> from now, and again that long after each run it starts ends. Replaces the loop there was, which is returned.</summary>
    public ScheduleEntry? SetLoop(TimeSpan interval, string prompt)
    {
        RequireCanSchedule();
        var replaced = _schedule.SetLoop(interval, prompt);
        SaveSchedule();
        return replaced;
    }

    /// <summary>Removes every entry, the user's loop and the model's wake-up alike; returns what was removed.</summary>
    public IReadOnlyList<ScheduleEntry> ClearSchedule()
    {
        var removed = _schedule.Clear();
        if (removed.Count > 0)
        {
            SaveSchedule();
        }

        return removed;
    }

    /// <summary>
    /// Takes the entry that is due, for the front end to run with <see cref="RunScheduledAsync"/>; null when none is, or where the schedule does not tick.
    /// An entry that came due while no kc held the session is run once, with a notice; the times it missed are not made up.
    /// </summary>
    public ScheduleEntry? TakeDue()
    {
        if (!CanSchedule || _schedule.TakeDue() is not { } entry)
        {
            return null;
        }

        if (entry.Due <= _schedule.OpenedAt)
        {
            Notify($"overdue {entry.Summary} (was due {Timestamps.LocalShort(entry.Due.Value)}), running now");
        }

        SaveSchedule();
        return entry;
    }

    /// <summary>Runs the turn of a scheduled entry, started by its synthetic message; on a session with a goal it is a turn of the goal loop. The repeat guard starts over: the same call once per scheduled turn is not a model caught in a loop.</summary>
    public Task<RunResult> RunScheduledAsync(ScheduleEntry entry, CancellationToken cancellationToken, RunLimits? limits = null)
    {
        Permissions.ResetRepeats();
        string text = ScheduledMessage.Text(entry);
        string source = ScheduledMessage.SourceOf(entry);
        if (Goal is not null)
        {
            return GoalRunAsync(text, images: null, startedNow: false, cancellationToken, limits, source);
        }

        return RunAsync(text, cancellationToken, synthetic: true, limits, source: source);
    }

    /// <summary>A run ended: the entries that waited for it get their due time. Only where the schedule ticks.</summary>
    private void ArmSchedule()
    {
        if (!CanSchedule || _schedule.IsEmpty)
        {
            return;
        }

        _schedule.ArmPending();
        SaveSchedule();
    }

    private void RequireCanSchedule()
    {
        if (!CanSchedule)
        {
            throw new SessionException(IsSubAgent || Info.ParentId is not null
                ? "A sub-agent or a child session cannot schedule turns."
                : "Scheduled turns need a kc that stays open between turns: the window or kc run --cli-interactive.");
        }
    }

    private void SaveSchedule()
    {
        Info.Schedule = _schedule.Entries;
        _services.Store.UpdateSession(Info);
        RaiseChanged();
    }
}
