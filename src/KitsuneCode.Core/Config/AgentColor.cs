using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

/// <summary>The <c>color</c> of an agent: <c>#rrggbb</c>, hex only.</summary>
public static partial class AgentColor
{
    public static bool TryParse(string? text, out (byte R, byte G, byte B) rgb)
    {
        rgb = default;
        if (text is null || !HexPattern().IsMatch(text)) return false;
        rgb = (Convert.ToByte(text[1..3], 16), Convert.ToByte(text[3..5], 16), Convert.ToByte(text[5..7], 16));
        return true;
    }

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexPattern();
}
