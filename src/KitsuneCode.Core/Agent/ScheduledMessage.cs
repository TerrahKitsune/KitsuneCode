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

    public static string SourceOf(ScheduleEntry entry) => entry.IsWakeUp ? WakeUpSource : LoopSource;

    public static string Text(ScheduleEntry entry) => entry.IsWakeUp
        ? $"""
            This is the wake-up you scheduled, waiting for: {entry.Description}

            {entry.Prompt}
            """
        : $"""
            This comes from the user's /loop, which sends it every {Duration.Format(entry.Interval)} after a turn ends.

            {entry.Prompt}
            """;
}
