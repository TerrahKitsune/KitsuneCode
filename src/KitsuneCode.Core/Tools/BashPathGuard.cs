using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// The places a bash command line names: <see cref="Outside"/> are resolved paths outside the working folder,
/// <see cref="Unresolvable"/> are words that can't be resolved (a variable, <c>$(…)</c>), and <see cref="Writes"/> are the
/// redirect targets inside the working folder.
/// </summary>
public sealed record BashPathScan(IReadOnlyList<string> Outside, IReadOnlyList<string> Unresolvable, IReadOnlyList<string> Writes)
{
    public static readonly BashPathScan None = new([], [], []);
}

/// <summary>
/// Finds the paths a command line names, so <c>externalPaths</c> can apply to bash. It reads what the model wrote;
/// it is not a sandbox: a program the command runs can still write anywhere.
/// </summary>
public static partial class BashPathGuard
{
    static readonly HashSet<string> IgnoredTargets = new(StringComparer.OrdinalIgnoreCase) { "/dev/null", "/dev/stdout", "/dev/stderr", "nul", "$null" };
    static readonly HashSet<string> DirectoryChangers = new(StringComparer.OrdinalIgnoreCase) { "cd", "pushd", "chdir", "set-location", "sl" };
    // Commands whose quoted words are patterns or scripts, so a lone "/" or a regex among them is not a path.
    static readonly HashSet<string> ExpressionCommands = new(StringComparer.OrdinalIgnoreCase) { "sed", "awk", "gawk", "grep", "egrep", "fgrep", "rg", "tr", "perl", "expr", "select-string", "sls" };
    static readonly HashSet<string> ExpressionOperators = new(StringComparer.OrdinalIgnoreCase) { "-replace", "-creplace", "-ireplace", "-split", "-match", "-notmatch", "-like", "-notlike" };
    // Commands that only print their words.
    static readonly HashSet<string> DisplayCommands = new(StringComparer.OrdinalIgnoreCase) { "echo", "printf", "write-output", "write-host" };
    static readonly HashSet<string> SpecialVariables = new(StringComparer.OrdinalIgnoreCase) { "_", "null", "true", "false", "PSItem" };

    public static BashPathScan Scan(string command, string workingFolder, string tempFolder, ShellKind shell, string? runsIn = null)
    {
        var outside = new List<string>();
        var unresolvable = new List<string>();
        var writes = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string baseFolder = runsIn ?? workingFolder;

        bool IsOutside(string path) => !ToolPaths.IsInside(path, workingFolder) && !ToolPaths.IsInside(path, tempFolder);
        void Check(string path) { if (IsOutside(path) && !outside.Contains(path)) outside.Add(path); }
        void CannotCheck(string word) { if (!unresolvable.Contains(word)) unresolvable.Add(word); }

        foreach (var segment in PermissionRules.CommandSegments(command, shell == ShellKind.PowerShell))
        {
            var tokens = Tokens(segment, shell);
            int commandIndex = CommandIndex(tokens);
            if (commandIndex < tokens.Count && SplitCdDots(tokens[commandIndex]) is { } cdDots) { tokens[commandIndex] = cdDots[0]; tokens.Insert(commandIndex + 1, cdDots[1]); }
            string commandName = commandIndex < tokens.Count ? CommandName(tokens[commandIndex]) : "";
            bool changesDirectory = DirectoryChangers.Contains(commandName);
            bool expressions = ExpressionCommands.Contains(commandName);
            bool displays = DisplayCommands.Contains(commandName);
            bool targetSeen = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (IsRedirect(token))
                {
                    // A target that is a substitution was split off the segment by the separators.
                    if (i + 1 == tokens.Count) { CannotCheck("a substitution"); continue; }
                    // A here-document or here-string takes text, not a file.
                    if (token.Contains("<<")) { i++; continue; }
                    string target = tokens[++i];
                    if (IgnoredTargets.Contains(target)) continue;
                    string expanded = ExpandHome(target, home);
                    if (expanded.AsSpan().IndexOfAny("$`%") >= 0 || TildeUser().IsMatch(expanded) || Resolve(expanded, baseFolder, tempFolder, shell) is not { } path) CannotCheck(target);
                    else
                    {
                        Check(path);
                        if (token.Contains('>') && ToolPaths.IsInside(path, workingFolder) && !writes.Contains(target)) writes.Add(target);
                    }
                    continue;
                }

                string argument = token;
                if (i > commandIndex && changesDirectory && !targetSeen && !argument.StartsWith('-'))
                {
                    targetSeen = true;
                    if (argument == "-") continue;
                    if (VariableStart(ExpandHome(argument, home)) || TildeUser().IsMatch(argument)) CannotCheck(argument);
                    else if (Resolve(ExpandHome(argument, home), baseFolder, tempFolder, shell) is { } directory) Check(directory);
                    continue;
                }
                bool expression = expressions || (i > 0 && ExpressionOperators.Contains(tokens[i - 1]));
                if (i == commandIndex && argument == "/") continue; // a quoted | splits a command, which leaves a lone / as the first word of a piece
                switch (Classify(argument, expression, displays, home, shell))
                {
                    case (WordKind.Unresolvable, var word): CannotCheck(word); break;
                    case (WordKind.Path, var candidate) when Resolve(candidate, baseFolder, tempFolder, shell) is { } resolved: Check(resolved); break;
                }
            }
            // A bare cd goes to the home folder.
            if (changesDirectory && !targetSeen) Check(home);
        }
        return new BashPathScan(outside, unresolvable, writes);
    }

    enum WordKind { None, Path, Unresolvable }

    /// <summary>
    /// What a word names: a path (<c>C:\x</c>, <c>/c/x</c> in Git Bash, <c>~/x</c>, anything with a <c>..</c> step), or a place that can't be
    /// known (a variable, <c>~user</c>). The path may start anywhere in the word, after a <c>=</c>, <c>,</c>, <c>{</c>, <c>(</c> or <c>:</c> or
    /// glued to a short flag (<c>of=/x</c>, <c>-C/</c>, <c>{/etc/passwd,}</c>).
    /// </summary>
    static (WordKind, string) Classify(string word, bool expression, bool displayOnly, string home, ShellKind shell)
    {
        if (UrlScheme().IsMatch(word)) return (WordKind.None, "");
        for (int p = 0; p < word.Length; p++)
        {
            if (p > 0 && !IsBoundary(word, p)) continue;
            string suffix = word[p..];
            if (p > 0 && word[p - 1] == ':' && suffix.StartsWith("//")) return (WordKind.None, ""); // the authority of a URL
            if (IgnoredTargets.Contains(suffix)) continue;
            if (expression && IsExpression(suffix)) continue;
            string expanded = ExpandHome(suffix, home);
            if (!displayOnly && (VariableStart(expanded) || TildeUser().IsMatch(expanded))) return (WordKind.Unresolvable, suffix);
            if (IsPathStart(expanded, shell)) return (WordKind.Path, expanded);
        }
        return (WordKind.None, "");
    }

    static bool IsBoundary(string word, int p) =>
        word[p - 1] is '=' or ',' or '{' or '(' or '[' || (word[p - 1] == ':' && p > 1) || (p == 2 && word[0] == '-' && char.IsLetter(word[1]));

    static bool IsPathStart(string value, ShellKind shell)
    {
        if (ParentStep().IsMatch(value)) return true;
        if (!OperatingSystem.IsWindows()) return value.StartsWith('/'); // any /… is absolute; drive letters and /c/… mean nothing here
        if (DriveRooted().IsMatch(value) || value.StartsWith(@"\\")) return true;
        if (shell == ShellKind.PowerShell) return value.StartsWith('\\'); // \x is the root of the current drive; /c is a switch there, not a drive
        return value.StartsWith('/'); // Git Bash: /c/x is a drive, /etc and /usr are inside Git's install folder
    }

    /// <summary>A variable that stands where a path would, other than the ones that are never a path.</summary>
    static bool VariableStart(string value)
    {
        if (VariableForm().Match(value) is not { Success: true } m) return false;
        return !SpecialVariables.Contains(m.Groups["name"].Value);
    }

    /// <summary>
    /// Whether a word is an expression (a lone <c>/</c> separator, a regex, a sed script) and not a path. Only the words of commands that
    /// take expressions are read this way: <c>rm -rf "/"</c> names the root, <c>'/c/Users/x'</c> and <c>"/etc/hosts"</c> are still paths.
    /// </summary>
    static bool IsExpression(string value) => value == "/" || SedScript().IsMatch(value) || (value.StartsWith('/') && RegexConstruct().IsMatch(value));

    static string CommandName(string word) => Path.GetFileNameWithoutExtension(word.Replace('\\', '/'));

    /// <summary>The first word that is not a <c>NAME=value</c> assignment or a redirect: the command.</summary>
    static int CommandIndex(List<string> tokens)
    {
        int i = 0;
        while (i < tokens.Count && !IsRedirect(tokens[i]) && Assignment().IsMatch(tokens[i])) i++;
        return i;
    }

    /// <summary>PowerShell accepts <c>cd..</c>: the command and its argument as two words, or null.</summary>
    static string[]? SplitCdDots(string word) =>
        CdDots().Match(word) is { Success: true } m ? [m.Groups[1].Value, m.Groups[2].Value] : null;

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

    /// <summary>Marks a word as a redirect operator, so a quoted ">" is never taken for one.</summary>
    const char RedirectMark = (char)1;

    static bool IsRedirect(string token) => token.Length > 0 && token[0] == RedirectMark;

    /// <summary>
    /// The words of a segment, split at whitespace, with redirect operators (<c>&gt;</c>, <c>2&gt;&gt;</c>, <c>&gt;|</c>, <c>&lt;</c>, <c>&lt;&lt;</c>) as
    /// words of their own. A <c>&gt;</c> inside quotes is part of its word, not a redirect. Quotes are dropped and a quoted string still
    /// splits at its spaces, so the path scan sees every word whatever it is quoted in. In bash a backslash before a symbol is dropped
    /// (<c>\/etc</c> is <c>/etc</c>) and <c>$'…'</c> is a quoted string.
    /// </summary>
    static List<string> Tokens(string segment, ShellKind shell)
    {
        var tokens = new List<string>();
        var word = new System.Text.StringBuilder();
        char quote = '\0';
        void Flush()
        {
            if (word.Length > 0) tokens.Add(word.ToString());
            word.Clear();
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
            if (c is '\'' or '"') { quote = c; continue; }
            if (c == '$' && i + 1 < segment.Length && segment[i + 1] == '\'' && shell == ShellKind.Bash) continue;
            if (c == '\\' && shell == ShellKind.Bash && i + 1 < segment.Length && !char.IsLetterOrDigit(segment[i + 1]) && !char.IsWhiteSpace(segment[i + 1])) { word.Append(segment[++i]); continue; }
            if (char.IsWhiteSpace(c)) { Flush(); continue; }
            if (c is not ('>' or '<')) { word.Append(c); continue; }

            // An operator keeps the file descriptor digits in front of it (2>), unless they end a longer word.
            string digits = word.Length > 0 && word.ToString().All(char.IsAsciiDigit) ? word.ToString() : "";
            if (digits.Length > 0) word.Clear();
            Flush();
            var op = new System.Text.StringBuilder().Append(RedirectMark).Append(digits).Append(c);
            while (i + 1 < segment.Length && segment[i + 1] == c && op.Length < 6) { op.Append(c); i++; }
            if (c == '>' && i + 1 < segment.Length && segment[i + 1] == '|') { op.Append('|'); i++; }
            tokens.Add(op.ToString());
        }
        Flush();
        return tokens;
    }

    [GeneratedRegex(@"^(?:~|\$HOME|\$\{HOME\}|\$USERPROFILE|\$\{USERPROFILE\}|\$env:USERPROFILE|\$env:HOME|%USERPROFILE%)(?=$|[\\/])", RegexOptions.IgnoreCase)]
    private static partial Regex HomeForm();

    [GeneratedRegex(@"^~[A-Za-z_]")]
    private static partial Regex TildeUser();

    [GeneratedRegex(@"^(?:\$\{(?<name>[^}]*)\}|\$env:(?<name>\w+)|\$(?<name>[A-Za-z_]\w*)|%(?<name>[A-Za-z_]\w*)%)", RegexOptions.IgnoreCase)]
    private static partial Regex VariableForm();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"^(cd|chdir|sl)(\.\.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CdDots();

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
