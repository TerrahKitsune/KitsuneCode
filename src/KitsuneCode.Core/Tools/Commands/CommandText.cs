using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools.Commands;

/// <summary>Writing a value into the text of a command's parameter.</summary>
public static class CommandText
{
    /// <summary>
    /// Wraps the value in <paramref name="quote"/> and puts <paramref name="escape"/> in front of the quote symbol wherever it appears in it.
    /// A single-character escape other than the quote symbol is put in front of itself too, so a value ending in it cannot swallow the closing
    /// quote. Without a quote the value is inserted as it is.
    /// </summary>
    public static string Quoted(string value, string? quote, string? escape)
    {
        if (string.IsNullOrEmpty(quote))
        {
            return value;
        }

        if (!string.IsNullOrEmpty(escape))
        {
            if (escape.Length == 1 && escape != quote)
            {
                value = value.Replace(escape, escape + escape);
            }

            value = value.Replace(quote, escape + quote);
        }
        return quote + value + quote;
    }

    /// <summary>The value as one word of the shell, whatever it contains: single quotes in bash, and in PowerShell, which also reads the typographic single quotes as quotes.</summary>
    public static string ShellWord(string value, ShellKind shell) =>
        shell == ShellKind.Bash
            ? "'" + value.Replace("'", "'\\''") + "'"
            : "'" + string.Concat(value.Select(c => c is '\'' or '‘' or '’' or '‚' or '‛' ? $"{c}{c}" : c.ToString())) + "'";

    /// <summary>A full path with forward slashes, which both shells and every program on Windows read.</summary>
    public static string ForwardSlashes(string fullPath) => fullPath.Replace('\\', '/');
}
