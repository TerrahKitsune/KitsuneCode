using System.Text;
using Terminal.Gui.Text;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// How much room text takes on the screen. A character is not always one column: CJK characters and most emoji take
/// two, combining marks none, and a character outside the basic plane is two <see cref="char"/>s.
/// </summary>
internal static class ScreenColumns
{
    public static int Of(Rune rune) => Math.Max(0, rune.GetColumns());

    public static int Of(ReadOnlySpan<char> text)
    {
        int columns = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            columns += Of(rune);
        }

        return columns;
    }

    /// <summary>
    /// How many <see cref="char"/>s from the start of <paramref name="text"/> fit in <paramref name="columns"/> columns. Whole characters only, and
    /// one that takes no room stays with the one before it.
    /// </summary>
    public static int Fitting(ReadOnlySpan<char> text, int columns)
    {
        int used = 0;
        int fitting = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int wide = Of(rune);
            if (wide > 0 && used + wide > columns)
            {
                break;
            }

            used += wide;
            fitting += rune.Utf16SequenceLength;
        }

        return fitting;
    }
}
