using System.Text;

namespace KitsuneCode.Cli.Ui;

/// <summary>Terminal.Gui reads the first <c>_</c> of a label as a hotkey marker and drops it; labels that show ids or model text turn that off with this.</summary>
internal static class NoHotKey
{
    public static readonly Rune Specifier = new('￿');
}
