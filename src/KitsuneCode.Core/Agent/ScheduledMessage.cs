using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The user message that starts a scheduled turn: <see cref="WakeUpSource"/> for the model's wake-up, <see cref="LoopSource"/> for the user's loop. Written to stand on
/// its own, so it still makes sense after a compaction or a restart.
/// </summary>
public static class ScheduledMessage
{
    public const string WakeUpSource = "wakeup";
    public const string LoopSource = "loop";

    private const string WakeUpLead = "This is the wake-up you scheduled, waiting for: ";

    public static string SourceOf(ScheduleEntry entry) => entry.IsWakeUp ? WakeUpSource : LoopSource;

    public static string Text(ScheduleEntry entry) => entry.IsWakeUp
        ? $"""
            {WakeUpLead}{entry.Description}

            {entry.Prompt}
            """
        : $"""
            This comes from the user's /loop, which sends it again {Duration.Format(entry.Interval)} after this turn ends.

            {entry.Prompt}
            """;

    /// <summary>How the window marks the message of a scheduled turn ("⏰ wake-up: the build to finish", "⏰ loop: check the logs"); null for any other message.</summary>
    public static string? Marker(string text, string? source)
    {
        string[] parts = text.ReplaceLineEndings("\n").Split("\n\n", 2);
        string rest = parts.Length > 1 ? parts[1] : string.Empty;
        return source switch
        {
            WakeUpSource => $"⏰ wake-up: {(parts[0].StartsWith(WakeUpLead, StringComparison.Ordinal) ? parts[0][WakeUpLead.Length..] : ScheduleEntry.Shorten(rest))}",
            LoopSource => $"⏰ loop: {ScheduleEntry.Shorten(rest)}",
            _ => null,
        };
    }
}
