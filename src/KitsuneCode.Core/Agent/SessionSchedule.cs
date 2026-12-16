using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The prompts a session runs later: at most one wake-up the model set and one loop the user set. Every countdown starts at the end of a run
/// (<see cref="ArmAll"/>), so nothing comes due while a run goes on; a wake-up leaves the schedule when it fires, a loop stays.
/// Safe to use from several threads.
/// </summary>
public sealed class SessionSchedule
{
    public static readonly TimeSpan MinWakeUpDelay = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxWakeUpDelay = TimeSpan.FromHours(24);
    public static readonly TimeSpan MinLoopInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLoopInterval = TimeSpan.FromHours(24);

    private readonly TimeProvider _time;
    private readonly List<ScheduleEntry> _entries;
    private readonly Lock _lock = new();

    public SessionSchedule(TimeProvider time, IEnumerable<ScheduleEntry> entries)
    {
        _time = time;
        OpenedAt = time.GetUtcNow();

        // A loop saved with no due time fired in a run that never ended (kc stopped during it): it is due when the schedule is read.
        _entries = [.. entries.Select(e => e.Due is null ? e with { Due = OpenedAt } : e)];
    }

    /// <summary>When the schedule was read: an entry due by then was due while no kc held the session.</summary>
    public DateTimeOffset OpenedAt { get; }

    public IReadOnlyList<ScheduleEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries];
            }
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count == 0;
            }
        }
    }

    public ScheduleEntry? WakeUp => Find(ScheduleEntry.WakeUp);

    public ScheduleEntry? Loop => Find(ScheduleEntry.Loop);

    /// <summary>The entry that comes due first, or null when none counts down.</summary>
    public ScheduleEntry? Next
    {
        get
        {
            lock (_lock)
            {
                return NextOf(_entries);
            }
        }
    }

    /// <summary>The earliest time an entry comes due, or null when none counts down.</summary>
    public DateTimeOffset? NextDue => Next?.Due;

    /// <summary>Refuses a wake-up delay outside 10 s to 24 h, naming the range.</summary>
    public static void CheckWakeUpDelay(TimeSpan delay)
    {
        if (delay < MinWakeUpDelay || delay > MaxWakeUpDelay)
        {
            throw new SessionException($"The delay must be from 10 to 86400 seconds (10 s to 24 h); {delay.TotalSeconds:0.###} is outside that.");
        }
    }

    /// <summary>Refuses a loop interval outside 1 min to 24 h, naming the range.</summary>
    public static void CheckLoopInterval(TimeSpan interval)
    {
        if (interval < MinLoopInterval || interval > MaxLoopInterval)
        {
            throw new SessionException($"The interval must be from 1 minute to 24 hours (1m to 24h); {Duration.Format(interval)} is outside that.");
        }
    }

    /// <summary>Of saved entries, the one that comes due first, or null when none counts down.</summary>
    public static ScheduleEntry? NextOf(IEnumerable<ScheduleEntry> entries)
    {
        return entries.Where(e => e.Due is not null).OrderBy(e => e.Due).FirstOrDefault();
    }

    /// <summary>Sets the wake-up, due <paramref name="delay"/> from now; returns the one it replaced, or null.</summary>
    public ScheduleEntry? SetWakeUp(TimeSpan delay, string prompt, string description)
    {
        CheckWakeUpDelay(delay);
        return Set(new ScheduleEntry(ScheduleEntry.WakeUp, prompt, description, delay, _time.GetUtcNow() + delay));
    }

    /// <summary>Sets the loop, due <paramref name="interval"/> from now; returns the one it replaced, or null.</summary>
    public ScheduleEntry? SetLoop(TimeSpan interval, string prompt)
    {
        CheckLoopInterval(interval);
        return Set(new ScheduleEntry(ScheduleEntry.Loop, prompt, null, interval, _time.GetUtcNow() + interval));
    }

    /// <summary>A run ended: every entry counts its interval again from now.</summary>
    public void ArmAll()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                _entries[i] = _entries[i] with { Due = now + _entries[i].Interval };
            }
        }
    }

    /// <summary>
    /// Takes the entry that came due first, or null when none is due. A wake-up leaves the schedule; a loop stays and waits for the run it starts to end.
    /// </summary>
    public ScheduleEntry? TakeDue()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            var due = _entries.Where(e => e.Due <= now).OrderBy(e => e.Due).FirstOrDefault();
            if (due is null)
            {
                return null;
            }

            int index = _entries.IndexOf(due);
            if (due.IsWakeUp)
            {
                _entries.RemoveAt(index);
            }
            else
            {
                _entries[index] = due with { Due = null };
            }

            return due;
        }
    }

    /// <summary>Removes every entry; returns what was removed.</summary>
    public IReadOnlyList<ScheduleEntry> Clear()
    {
        lock (_lock)
        {
            var removed = _entries.ToList();
            _entries.Clear();
            return removed;
        }
    }

    private ScheduleEntry? Find(string kind)
    {
        lock (_lock)
        {
            return _entries.FirstOrDefault(e => e.Kind == kind);
        }
    }

    private ScheduleEntry? Set(ScheduleEntry entry)
    {
        lock (_lock)
        {
            int index = _entries.FindIndex(e => e.Kind == entry.Kind);
            if (index < 0)
            {
                _entries.Add(entry);
                return null;
            }

            var replaced = _entries[index];
            _entries[index] = entry;
            return replaced;
        }
    }
}
