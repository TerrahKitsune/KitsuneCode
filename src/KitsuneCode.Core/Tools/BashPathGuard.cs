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
            bool changesDirectory = tokens.Count > 0 && DirectoryChangers.Contains(tokens[0]);
            bool targetSeen = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                string token = tokens[i];
                if (RedirectOperator().IsMatch(token))
                {
                    // A target that is a substitution was split off the segment by the separators.
                    if (i + 1 == tokens.Count) { unresolvable.Add("a substitution"); continue; }
                    string target = tokens[++i];
                    if (IgnoredTargets.Contains(target)) continue;
                    string expanded = ExpandHome(target, home);
                    if (expanded.AsSpan().IndexOfAny("$`%") >= 0 || Resolve(expanded, baseFolder, tempFolder, shell) is not { } path) unresolvable.Add(target);
                    else Check(path);
                    continue;
                }

                if (i == 0) continue;
                string argument = token;
                if (changesDirectory && !targetSeen && !argument.StartsWith('-'))
                {
                    targetSeen = true;
                    if (argument != "-" && Resolve(ExpandHome(argument, home), baseFolder, tempFolder, shell) is { } directory) Check(directory);
                    continue;
                }
                if (PathCandidate(argument, home, shell) is { } candidate && Resolve(candidate, baseFolder, tempFolder, shell) is { } resolved) Check(resolved);
            }
            // A bare cd goes to the home folder.
            if (changesDirectory && !targetSeen) Check(home);
        }
        return new BashPathScan(outside, unresolvable);
    }

    /// <summary>The part of an argument that looks like a path, or null: <c>C:\x</c>, <c>/c/x</c> (Git Bash), <c>~/x</c>, anything with a <c>..</c> step, and the value of <c>--flag=value</c>.</summary>
    static string? PathCandidate(string argument, string home, ShellKind shell)
    {
        if (UrlScheme().IsMatch(argument)) return null;
        string value = FlagValue().Match(argument) is { Success: true } flag ? flag.Groups[1].Value : argument;
        value = ExpandHome(value, home);
        if (IgnoredTargets.Contains(value)) return null;
        if (ParentStep().IsMatch(value)) return value;
        if (!OperatingSystem.IsWindows()) return value.StartsWith('/') ? value : null; // any /… is absolute; drive letters and /c/… mean nothing here
        if (DriveRooted().IsMatch(value) || value.StartsWith(@"\\")) return value;
        return shell == ShellKind.Bash && value.StartsWith('/') ? value : null; // Git Bash: /c/x is a drive, /etc and /usr are inside Git's install folder
    }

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

    static List<string> Tokens(string segment) => [.. TokenPattern().Matches(segment).Select(m => m.Value.Replace("\"", "").Replace("'", "")).Where(t => t.Length > 0)];

    [GeneratedRegex(@"\d*>>?\|?|[^\s>]+")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"^\d*>>?\|?$")]
    private static partial Regex RedirectOperator();

    [GeneratedRegex(@"^(?:~|\$HOME|\$\{HOME\}|\$USERPROFILE|\$\{USERPROFILE\}|\$env:USERPROFILE|\$env:HOME|%USERPROFILE%)(?=$|[\\/])", RegexOptions.IgnoreCase)]
    private static partial Regex HomeForm();

    [GeneratedRegex(@"^--?[\w-]+[=:](.+)$")]
    private static partial Regex FlagValue();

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
