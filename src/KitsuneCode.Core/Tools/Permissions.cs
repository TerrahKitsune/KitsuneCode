using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

public enum PermissionAnswer { AllowOnce, AlwaysAllow, Deny }

/// <summary>
/// A tool call that needs the user's approval, and why. <paramref name="Remembers"/> is what "Always allow" will remember;
/// <paramref name="Places"/> are the paths outside the working folder (and redirect targets that can't be checked) that made it ask.
/// </summary>
public sealed record PermissionRequest(string Tool, JsonElement Input, string Reason, string? Remembers = null, IReadOnlyList<string>? Places = null);

/// <summary>Asks the user about a call whose permission is <c>ask</c>.</summary>
public interface IPermissionPrompt
{
    Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken);
}

/// <summary>Headless mode: nobody can answer, so <c>ask</c> counts as deny.</summary>
public sealed class DenyingPermissionPrompt : IPermissionPrompt
{
    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(PermissionAnswer.Deny);
}

/// <summary>What a session remembers about permissions: "always allow" answers and the repeat guard's count.</summary>
public sealed class SessionPermissions(SessionPermissions? parent = null)
{
    readonly HashSet<string> _alwaysAllowed = [];
    string? _lastCall;
    int _repeats;

    /// <summary>Whether it was allowed always here, or by the session this one belongs to (a sub-agent's parent).</summary>
    public bool IsAlwaysAllowed(string key)
    {
        lock (_alwaysAllowed)
            if (_alwaysAllowed.Contains(key)) return true;
        return parent?.IsAlwaysAllowed(key) ?? false;
    }

    public void AlwaysAllow(string key) { lock (_alwaysAllowed) _alwaysAllowed.Add(key); }

    /// <summary>Counts a call; returns how many identical calls in a row came before it.</summary>
    public int CountRepeat(string tool, JsonElement input)
    {
        string signature = tool + "\n" + (input.ValueKind == JsonValueKind.Undefined ? "" : JsonNode.Parse(input.GetRawText())?.ToJsonString());
        lock (_alwaysAllowed)
        {
            _repeats = signature == _lastCall ? _repeats + 1 : 0;
            _lastCall = signature;
            return _repeats;
        }
    }
}

/// <summary>How an agent's <c>tools</c> map applies to tool names and bash commands.</summary>
public static partial class PermissionRules
{
    /// <summary>The entry for a tool: its exact name, else the most specific wildcard. Null means not listed.</summary>
    public static ToolPermission? For(IReadOnlyDictionary<string, ToolPermission> tools, string tool)
    {
        if (tools.TryGetValue(tool, out var exact)) return exact;
        return tools.Where(t => t.Key.Contains('*') && Wildcard(t.Key).IsMatch(tool))
            .OrderByDescending(t => t.Key.Length).Select(t => t.Value).FirstOrDefault();
    }

    /// <summary>
    /// A permission for one call. A shell command is split into the commands it chains (<c>;</c>, <c>&amp;</c>,
    /// <c>&amp;&amp;</c>, <c>||</c>, <c>|</c>, newlines, backticks, <c>$(…)</c>, <c>&lt;(…)</c>, <c>&gt;(…)</c>, PowerShell <c>@(…)</c>) and each
    /// part is decided on its own (deny patterns win, then allow, then ask, else the default); the call gets the
    /// strictest answer, so it is allowed only when every part is and denied when any part is. Where a command
    /// writes or reads is <see cref="BashPathGuard"/>'s business. PowerShell matches ignore case.
    /// </summary>
    public static Permission Decide(ToolPermission permission, string? command, bool ignoreCase = false)
    {
        if (command is null) return permission.Default;
        var segments = CommandSegments(command);
        if (segments.Count == 0) return permission.Default;
        return segments.Select(s => DecideSegment(permission, s, ignoreCase)).Aggregate(Stricter);
    }

    static Permission DecideSegment(ToolPermission permission, string segment, bool ignoreCase)
    {
        if (permission.Deny.Any(p => Wildcard(p, ignoreCase).IsMatch(segment))) return Permission.Deny;
        if (permission.Allow.Any(p => Wildcard(p, ignoreCase).IsMatch(segment))) return Permission.Allow;
        if (permission.Ask.Any(p => Wildcard(p, ignoreCase).IsMatch(segment))) return Permission.Ask;
        return permission.Default;
    }

    /// <summary>
    /// The commands a command line chains. Quotes are not honoured, so a quoted separator splits too: that can only
    /// make the answer stricter.
    /// </summary>
    public static IReadOnlyList<string> CommandSegments(string command) =>
        [.. SeparatorPattern().Split(FdDuplicationPattern().Replace(command, " "))
            .Select(s => s.Trim().TrimStart('(', '{').TrimEnd(')', '}').Trim())
            .Where(s => s.Length > 0)];

    /// <summary>
    /// What "Always allow" remembers for a bash command: per chained command its first word, plus the second when it
    /// is a subcommand (<c>dotnet test*</c>, <c>git log*</c>, <c>sleep*</c>).
    /// </summary>
    public static IReadOnlyList<string> Prefixes(string command, bool ignoreCase = false) =>
        [.. CommandSegments(command)
            .Select(s => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 0)
            .Select(words => (words.Length > 1 && SubcommandPattern().IsMatch(words[1]) ? $"{words[0]} {words[1]}" : words[0]) + "*")
            .Select(prefix => ignoreCase ? prefix.ToLowerInvariant() : prefix)
            .Distinct()];

    public static Permission Stricter(Permission a, Permission b) => (Permission)Math.Max((int)a, (int)b);

    /// <summary><c>*</c> matches any run of characters; everything else literally.</summary>
    public static Regex Wildcard(string pattern, bool ignoreCase = false) =>
        new("^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$",
            RegexOptions.Singleline | RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));

    [GeneratedRegex(@"\d*>&(?:\d+|-)")]
    private static partial Regex FdDuplicationPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex SubcommandPattern();

    [GeneratedRegex(@"\$\(|<\(|>\(|@\(|&&|\|\||[;&|`\r\n]")]
    private static partial Regex SeparatorPattern();
}
