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

    public static BashPathScan Scan(string command, string workingFolder, string tempFolder, ShellKind shell)
    {
        var outside = new List<string>();
        var unresolvable = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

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
                    string target = Unquote(tokens[++i]);
                    if (IgnoredTargets.Contains(target)) continue;
                    string expanded = ExpandHome(target, home);
                    if (expanded.AsSpan().IndexOfAny("$`%") >= 0 || Resolve(expanded, workingFolder, shell) is not { } path) unresolvable.Add(target);
                    else Check(path);
                    continue;
                }

                if (i == 0) continue;
                string argument = Unquote(token);
                if (changesDirectory && !targetSeen && !argument.StartsWith('-'))
                {
                    targetSeen = true;
                    if (argument != "-" && Resolve(ExpandHome(argument, home), workingFolder, shell) is { } directory) Check(directory);
                    continue;
                }
                if (PathCandidate(argument, home, shell) is { } candidate && Resolve(candidate, workingFolder, shell) is { } resolved) Check(resolved);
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
        string value = argument.StartsWith('-') && argument.IndexOf('=') is > 0 and var equals ? argument[(equals + 1)..] : argument;
        value = ExpandHome(value, home);
        if (DriveRooted().IsMatch(value) || ParentStep().IsMatch(value) || value.StartsWith(@"\\")) return value;
        if (shell == ShellKind.Bash && MsysRooted().IsMatch(value)) return value;
        return null;
    }

    static string? Resolve(string path, string workingFolder, ShellKind shell)
    {
        try
        {
            if (shell == ShellKind.Bash && MsysDriveOnly().IsMatch(path)) path += "/";
            return ToolPaths.Resolve(path, workingFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    static string ExpandHome(string value, string home) =>
        HomeForm().Match(value) is { Success: true } m ? home + value[m.Length..] : value;

    static string Unquote(string token) =>
        token.Length >= 2 && token[0] is '"' or '\'' && token[^1] == token[0] ? token[1..^1] : token;

    static List<string> Tokens(string segment) => [.. TokenPattern().Matches(segment).Select(m => m.Value)];

    [GeneratedRegex(@"\d*>>?\|?|""[^""]*""|'[^']*'|[^\s>]+")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"^\d*>>?\|?$")]
    private static partial Regex RedirectOperator();

    [GeneratedRegex(@"^(?:~|\$HOME|\$\{HOME\}|\$env:USERPROFILE|\$env:HOME|%USERPROFILE%)(?=$|[\\/])", RegexOptions.IgnoreCase)]
    private static partial Regex HomeForm();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DriveRooted();

    [GeneratedRegex(@"^/[A-Za-z](?:/|$)")]
    private static partial Regex MsysRooted();

    [GeneratedRegex(@"^/[A-Za-z]$")]
    private static partial Regex MsysDriveOnly();

    [GeneratedRegex(@"(?:^|[\\/])\.\.(?:[\\/]|$)")]
    private static partial Regex ParentStep();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://")]
    private static partial Regex UrlScheme();
}
