using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// One prompt on a session's schedule: the model's wake-up (<c>wakeup</c>, one-off) or the user's loop (<c>loop</c>, repeating). Its due time is
/// <see cref="Interval"/> after the end of the run that set the wake-up, or after <c>/loop</c> and then after the end of each run the loop started.
/// </summary>
/// <param name="Kind"><see cref="WakeUp"/> or <see cref="Loop"/>.</param>
/// <param name="Prompt">The message the scheduled turn is started with.</param>
/// <param name="Description">What a wake-up waits for ("the build to finish"); null for a loop.</param>
/// <param name="Interval">A wake-up's delay or a loop's interval.</param>
/// <param name="Due">When it fires; null until the run it waits for ends: the run that set a wake-up, or the one a loop started.</param>
public sealed record ScheduleEntry(string Kind, string Prompt, string? Description, TimeSpan Interval, DateTimeOffset? Due)
{
    public const string WakeUp = "wakeup";
    public const string Loop = "loop";

    public bool IsWakeUp => Kind == WakeUp;

    /// <summary>What the entry is about, as kc shows it: a wake-up's description, or a loop's prompt on one line, shortened.</summary>
    public string Label => IsWakeUp ? Description ?? Shorten(Prompt) : Shorten(Prompt);

    /// <summary>One line naming the entry, for the messages that list what was set, replaced or removed.</summary>
    public string Summary => IsWakeUp ? $"wake-up: {Label}" : $"loop every {Duration.Format(Interval)}: {Label}";

    /// <summary>The first line of <paramref name="text"/>, cut to 60 characters.</summary>
    internal static string Shorten(string text)
    {
        string line = text.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..57] + "...";
    }
}
