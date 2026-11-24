using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// The places a bash command line names: <see cref="Outside"/> are resolved paths outside the working folder,
/// <see cref="Unresolvable"/> are redirection targets that can't be resolved (a variable, <c>$(…)</c>).
/// </summary>
public sealed record BashPathScan(IReadOnlyList<string> Outside, IReadOnlyList<string> Unresolvable)
{
    public static readonly BashPathScan None = new([], []);
}

/// <summary>
/// Finds the paths a command line names, so <c>externalPaths</c> can apply to bash. It reads what the model wrote;
/// it is not a sandbox: a program the command runs can still write anywhere.
/// </summary>
public static partial class BashPathGuard
{
    static readonly HashSet<string> IgnoredTargets = new(StringComparer.OrdinalIgnoreCase) { "/dev/null", "/dev/stdout", "/dev/stderr", "nul", "$null" };
    static readonly HashSet<string> DirectoryChangers = new(StringComparer.OrdinalIgnoreCase) { "cd", "pushd", "chdir", "set-location", "sl" };

    public static BashPathScan Scan(string command, string workingFolder, string tempFolder, ShellKind shell, string? runsIn = null)
    {
        var outside = new List<string>();
        var unresolvable = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string baseFolder = runsIn ?? workingFolder;

        bool IsOutside(string path) => !ToolPaths.IsInside(path, workingFolder) && !ToolPaths.IsInside(path, tempFolder);
        void Check(string path) { if (IsOutside(path) && !outside.Contains(path)) outside.Add(path); }

        foreach (var segment in PermissionRules.CommandSegments(command))
        {
            var tokens = Tokens(segment);
            bool changesDirectory = tokens.Count > 0 && DirectoryChangers.Contains(Plain(tokens[0]));
            bool targetSeen = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (IsRedirect(token))
                {
                    // A target that is a substitution was split off the segment by the separators.
                    if (i + 1 == tokens.Count) { unresolvable.Add("a substitution"); continue; }
                    string target = Plain(tokens[++i]);
                    if (IgnoredTargets.Contains(target)) continue;
                    string expanded = ExpandHome(target, home);
                    if (expanded.AsSpan().IndexOfAny("$`%") >= 0 || Resolve(expanded, baseFolder, tempFolder, shell) is not { } path) unresolvable.Add(target);
                    else Check(path);
                    continue;
                }

                if (i == 0) continue;
                bool quoted = IsQuoted(token);
                string argument = Plain(token);
                if (changesDirectory && !targetSeen && !argument.StartsWith('-'))
                {
                    targetSeen = true;
                    if (argument != "-" && Resolve(ExpandHome(argument, home), baseFolder, tempFolder, shell) is { } directory) Check(directory);
                    continue;
                }
                if (PathCandidate(argument, quoted, home, shell) is { } candidate && Resolve(candidate, baseFolder, tempFolder, shell) is { } resolved) Check(resolved);
            }
            // A bare cd goes to the home folder.
            if (changesDirectory && !targetSeen) Check(home);
        }
        return new BashPathScan(outside, unresolvable);
    }

    /// <summary>The part of an argument that looks like a path, or null: <c>C:\x</c>, <c>/c/x</c> (Git Bash), <c>~/x</c>, anything with a <c>..</c> step, and the value of <c>--flag=value</c>.</summary>
    static string? PathCandidate(string argument, bool quoted, string home, ShellKind shell)
    {
        if (UrlScheme().IsMatch(argument)) return null;
        string value = FlagValue().Match(argument) is { Success: true } flag ? flag.Groups[1].Value : argument;
        value = ExpandHome(value, home);
        if (IgnoredTargets.Contains(value)) return null;
        if (quoted && IsExpression(value)) return null;
        if (ParentStep().IsMatch(value)) return value;
        if (!OperatingSystem.IsWindows()) return value.StartsWith('/') ? value : null; // any /… is absolute; drive letters and /c/… mean nothing here
        if (DriveRooted().IsMatch(value) || value.StartsWith(@"\\")) return value;
        return shell == ShellKind.Bash && value.StartsWith('/') ? value : null; // Git Bash: /c/x is a drive, /etc and /usr are inside Git's install folder
    }

    /// <summary>
    /// Whether a quoted word is an expression (a lone <c>"/"</c> separator, a regex, a sed script) and not a path. Narrow on purpose:
    /// <c>'/c/Users/x'</c> and <c>"/etc/hosts"</c> are still paths.
    /// </summary>
    static bool IsExpression(string value) => value == "/" || SedScript().IsMatch(value) || (value.StartsWith('/') && RegexConstruct().IsMatch(value));

    /// <summary>Marks a word that had quotes in it, so a regex or a separator in quotes is told from a path.</summary>
    const char QuotedMark = (char)2;

    static bool IsQuoted(string token) => token.Length > 0 && token[0] == QuotedMark;

    static string Plain(string token) => IsQuoted(token) ? token[1..] : token;

    static string? Resolve(string path, string workingFolder, string tempFolder, ShellKind shell)
    {
        try
        {
            if (OperatingSystem.IsWindows() && shell == ShellKind.Bash)
            {
                if (MsysDriveOnly().IsMatch(path)) path += "/";
                else if (MsysTemp().IsMatch(path)) path = tempFolder + path[4..];
            }
            return ToolPaths.Resolve(path, workingFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    static string ExpandHome(string value, string home) =>
        HomeForm().Match(value) is { Success: true } m ? home + value[m.Length..] : value;

    /// <summary>
    /// The words of a segment, split at whitespace, with redirect operators (<c>&gt;</c>, <c>2&gt;&gt;</c>, <c>&gt;|</c>) as words of their
    /// own. A <c>&gt;</c> inside quotes is part of its word, not a redirect. Quotes are dropped and a quoted string still
    /// splits at its spaces, so the path scan sees every word whatever it is quoted in.
    /// </summary>
    /// <summary>Marks a word as a redirect operator, so a quoted ">" is never taken for one.</summary>
    const char RedirectMark = (char)1;

    static bool IsRedirect(string token) => token.Length > 0 && token[0] == RedirectMark;

    static List<string> Tokens(string segment)
    {
        var tokens = new List<string>();
        var word = new System.Text.StringBuilder();
        char quote = '\0';
        bool hadQuote = false;
        void Flush()
        {
            if (word.Length > 0) tokens.Add((hadQuote ? QuotedMark.ToString() : "") + word);
            word.Clear();
            hadQuote = false;
        }
        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (char.IsWhiteSpace(c)) Flush();
                else word.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; hadQuote = true; continue; }
            if (char.IsWhiteSpace(c)) { Flush(); continue; }
            if (c != '>') { word.Append(c); continue; }

            // An operator keeps the file descriptor digits in front of it (2>), unless they end a longer word.
            string digits = word.Length > 0 && word.ToString().All(char.IsAsciiDigit) ? word.ToString() : "";
            if (digits.Length > 0) word.Clear();
            Flush();
            var op = new System.Text.StringBuilder().Append(RedirectMark).Append(digits).Append('>');
            if (i + 1 < segment.Length && segment[i + 1] == '>') { op.Append('>'); i++; }
            if (i + 1 < segment.Length && segment[i + 1] == '|') { op.Append('|'); i++; }
            tokens.Add(op.ToString());
        }
        Flush();
        return tokens;
    }

    [GeneratedRegex(@"^(?:~|\$HOME|\$\{HOME\}|\$USERPROFILE|\$\{USERPROFILE\}|\$env:USERPROFILE|\$env:HOME|%USERPROFILE%)(?=$|[\\/])", RegexOptions.IgnoreCase)]
    private static partial Regex HomeForm();

    [GeneratedRegex(@"^--?[\w-]+[=:](.+)$")]
    private static partial Regex FlagValue();

    // s/…/…/flags or s|…|…|flags, y/…/…/: the delimiter is any punctuation character.
    [GeneratedRegex(@"^[sy]([^\w\s]).*\1.*\1[a-zA-Z]*$")]
    private static partial Regex SedScript();

    // [^…], [abc], \. \/ \w \d \s, an alternation, .* or .+, a group with a quantifier, (?…), an anchor at the end, or a group left open (the command splits at a quoted `|`).
    [GeneratedRegex(@"\[\^|\[[^\]]+\]|\\[./wdsWDS]|\||\.[*+]|\)[*+?]|\(\?|\$$|\([^)]*$")]
    private static partial Regex RegexConstruct();

    [GeneratedRegex(@"^/tmp(?:/|$)")]
    private static partial Regex MsysTemp();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DriveRooted();

    [GeneratedRegex(@"^/[A-Za-z]$")]
    private static partial Regex MsysDriveOnly();

    [GeneratedRegex(@"(?:^|[\\/])\.\.(?:[\\/]|$)")]
    private static partial Regex ParentStep();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://")]
    private static partial Regex UrlScheme();
}
