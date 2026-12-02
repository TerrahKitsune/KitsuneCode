namespace KitsuneCode.Cli;

/// <summary>Text from a model, a tool or a stored session as it may reach a terminal: without the characters a terminal takes as commands.</summary>
internal static class TerminalText
{
    /// <summary>Control characters (escape sequences start with one, and so do the 8-bit forms of them) become U+FFFD; line breaks (CR and LF) and tabs stay.</summary>
    public static string Clean(string text)
    {
        if (!text.Any(IsControl))
        {
            return text;
        }

        return string.Create(text.Length, text, (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                span[i] = IsControl(source[i]) ? '\uFFFD' : source[i];
            }
        });
    }

    private static bool IsControl(char c) => (c < ' ' && c is not ('\n' or '\r' or '\t')) || c == '\u007F' || (c >= '\u0080' && c <= '\u009F');
}
