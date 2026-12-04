namespace KitsuneCode.Core.Agent;

/// <summary>
/// Finds a passage that a streamed text ends with over and over, back to back: a model caught in a loop. Only exact
/// repeats count, so a table or a list with rows that differ is not one.
/// </summary>
internal static class RepeatedTail
{
    /// <summary>The repeats together are at least this long, so a short word said a few times is not a loop.</summary>
    public const int MinSpan = 2000;

    /// <summary>The longest passage looked for.</summary>
    public const int MaxPassage = 4000;

    private const int ProbeLength = 32;

    /// <summary>
    /// The length of the passage <paramref name="text"/> ends with at least <paramref name="repeats"/> times in a row, the
    /// repeats covering at least <see cref="MinSpan"/> characters. 0 when it ends with no such passage.
    /// </summary>
    public static int PassageLength(ReadOnlySpan<char> text, int repeats)
    {
        if (text.Length < MinSpan)
        {
            return 0;
        }

        int windowLength = Math.Min(text.Length, Math.Max(MaxPassage * repeats, MinSpan));
        var window = text[^windowLength..];
        var probe = window[^ProbeLength..];

        // Each earlier place the last characters stand at is a passage length to try, the shortest first.
        int searchEnd = window.Length - 1;
        while (true)
        {
            int at = window[..searchEnd].LastIndexOf(probe);
            if (at < 0)
            {
                return 0;
            }

            int passage = window.Length - ProbeLength - at;
            if (passage > MaxPassage)
            {
                return 0;
            }

            if (EndsWithRepeats(window, passage, repeats))
            {
                return passage;
            }

            searchEnd = at + ProbeLength - 1;
        }
    }

    private static bool EndsWithRepeats(ReadOnlySpan<char> window, int passage, int repeats)
    {
        int span = Math.Max(passage * repeats, MinSpan);
        if (window.Length < span)
        {
            return false;
        }

        for (int i = window.Length - span + passage; i < window.Length; i++)
        {
            if (window[i] != window[i - passage])
            {
                return false;
            }
        }

        return true;
    }
}
