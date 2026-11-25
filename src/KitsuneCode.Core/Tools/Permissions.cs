using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

public enum PermissionAnswer { AllowOnce, AlwaysAllow, Deny }

/// <summary>
/// A tool call that needs the user's approval, and why. <paramref name="Remembers"/> is what "Always allow" will remember;
/// <paramref name="Places"/> are the paths outside the working folder (and redirect targets that can't be checked) that made it ask.
/// <paramref name="RepeatedCalls"/> marks the request that the model made the same call that many times in a row and was told to stop:
/// it is answered with allow or deny only.
/// </summary>
public sealed record PermissionRequest(string Tool, JsonElement Input, string Reason, string? Remembers = null, IReadOnlyList<string>? Places = null, bool PowerShell = false, string? WorkingFolder = null, int? RepeatedCalls = null);

/// <summary>Asks the user about a call whose permission is <c>ask</c>.</summary>
public interface IPermissionPrompt
{
    Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken);

    /// <summary>Whether anyone can answer: false when nobody is attached, so a call that would ask is refused instead.</summary>
    bool CanAsk => true;
}

/// <summary>Headless mode: nobody can answer, so <c>ask</c> counts as deny.</summary>
public sealed class DenyingPermissionPrompt : IPermissionPrompt
{
    public bool CanAsk => false;

    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(PermissionAnswer.Deny);
}

/// <summary>What a session remembers about permissions: "always allow" answers and the repeat guard's count.</summary>
public sealed class SessionPermissions(SessionPermissions? parent = null)
{
    readonly HashSet<string> _alwaysAllowed = [];
    readonly Lock _repeatGate = new();
    readonly HashSet<string> _repeatsAllowedFor = [];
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
        lock (_repeatGate)
        {
            _repeats = signature == _lastCall ? _repeats + 1 : 0;
            _lastCall = signature;
            return _repeats;
        }
    }

    /// <summary>Starts the repeat guard over, as if the last call had not been made (the user allowed a repeated call).</summary>
    public void ResetRepeats()
    {
        lock (_repeatGate)
        {
            _lastCall = null;
            _repeats = 0;
        }
    }

    /// <summary>
    /// Whether a coordinator may allow this repeated call of a child on its own: the first time for a given call it may, a second
    /// time it may not. Returns true (and remembers the call) for the first.
    /// </summary>
    public bool AllowRepeatOnce(string call)
    {
        lock (_repeatGate) return _repeatsAllowedFor.Add(call);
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
    /// <c>&amp;&amp;</c>, <c>||</c>, <c>|</c>, newlines, backticks, <c>$(…)</c>, <c>&lt;(…)</c>, <c>&gt;(…)</c>, PowerShell <c>@(…)</c>, and for
    /// PowerShell every <c>(</c> and <c>{</c>) and each part is decided on its own (deny patterns win, then allow, then ask, else the
    /// default); the call gets the strictest answer, so it is allowed only when every part is and denied when any part is. A pattern
    /// is matched against the command as written and against its <see cref="Normalize">plain form</see>, so another spelling of the
    /// same command meets the same rule. Where a command writes or reads is <see cref="BashPathGuard"/>'s business. PowerShell
    /// matches ignore case.
    /// </summary>
    public static Permission Decide(ToolPermission permission, string? command, bool powershell = false)
    {
        if (command is null) return permission.Default;
        var segments = CommandSegments(command, powershell);
        if (segments.Count == 0) return permission.Default;
        return segments.Select(s => DecideSegment(permission, s, powershell)).Aggregate(Stricter);
    }

    static Permission DecideSegment(ToolPermission permission, string segment, bool powershell)
    {
        string[] forms = [string.Join(' ', Words(segment)), Normalize(segment)];
        bool Matches(IEnumerable<string> patterns) => patterns.Any(p => forms.Any(form => Wildcard(p, powershell).IsMatch(form)));
        if (Matches(permission.Deny)) return Permission.Deny;
        if (Matches(permission.Allow)) return Permission.Allow;
        if (Matches(permission.Ask)) return Permission.Ask;
        return permission.Default;
    }

    /// <summary>
    /// The commands a command line chains. Quotes are not honoured, so a quoted separator splits too: that can only
    /// make the answer stricter.
    /// </summary>
    public static IReadOnlyList<string> CommandSegments(string command, bool powershell = false) =>
        [.. (powershell ? PowerShellSeparatorPattern() : SeparatorPattern()).Split(FdDuplicationPattern().Replace(command, " "))
            .Select(Unwrap)
            .Where(s => s.Length > 0)];

    /// <summary>A segment without the brackets of a group around it: leading <c>(</c> and <c>{</c>, and closing ones nothing opened.</summary>
    static string Unwrap(string segment)
    {
        string text = segment.Trim().TrimStart('(', '{').Trim();
        while (text.Length > 0 && text[^1] is ')' or '}' && text.Count(c => c == text[^1]) > text.Count(c => c == (text[^1] == ')' ? '(' : '{')))
            text = text[..^1].TrimEnd();
        return text;
    }

    static readonly HashSet<string> ShellKeywords = new(StringComparer.OrdinalIgnoreCase) { "if", "then", "else", "elif", "fi", "do", "done", "while", "until", "!", "{", "}", "time" };
    static readonly HashSet<string> Wrappers = new(StringComparer.OrdinalIgnoreCase) { "command", "builtin", "exec", "env", "nohup", "sudo", "doas", "nice" };
    static readonly HashSet<string> GitOptionsWithValue = new(StringComparer.Ordinal) { "-C", "-c", "--git-dir", "--work-tree", "--namespace", "--exec-path", "--super-prefix" };

    /// <summary>The words of a segment, split at any whitespace, with quotes dropped.</summary>
    static List<string> Words(string segment) =>
        [.. segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Replace("\"", "").Replace("'", "")).Where(w => w.Length > 0)];

    /// <summary>
    /// The command of a segment in its plainest spelling: whitespace collapsed, quotes dropped, leading keywords, assignments and wrappers
    /// (<c>then</c>, <c>X=1</c>, <c>env</c>, <c>command</c>) removed, the program name without its folder or <c>.exe</c> (<c>/usr/bin/rm</c>,
    /// <c>\rm</c>), and git's global options (<c>-C x</c>, <c>-c k=v</c>) skipped.
    /// </summary>
    public static string Normalize(string segment)
    {
        var words = Words(segment);
        int i = 0;
        while (i < words.Count)
        {
            if (ShellKeywords.Contains(words[i]) || Assignment().IsMatch(words[i])) { i++; continue; }
            if (!Wrappers.Contains(ProgramName(words[i]))) break;
            i++;
            while (i < words.Count && (words[i].StartsWith('-') || Assignment().IsMatch(words[i]))) i++;
        }
        if (i >= words.Count) return string.Join(' ', words);
        var rest = words.Skip(i).ToList();
        rest[0] = ProgramName(rest[0]);
        if (rest[0] == "git")
        {
            int j = 1;
            while (j < rest.Count && rest[j].StartsWith('-')) j += GitOptionsWithValue.Contains(rest[j]) ? 2 : 1;
            rest.RemoveRange(1, Math.Min(j, rest.Count) - 1);
        }
        return string.Join(' ', rest);
    }

    static bool IsAbsolute(string word) => word.StartsWith('/') || word.StartsWith('\\') || (word.Length > 2 && char.IsLetter(word[0]) && word[1] == ':');

    static string ProgramName(string word)
    {
        if (!IsAbsolute(word)) return word.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? word[..^4] : word;
        string name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>
    /// What "Always allow" remembers for a bash command: per chained command its first word, plus the second when it
    /// is a subcommand (<c>dotnet test*</c>, <c>git log*</c>, <c>sleep*</c>), read from the command's <see cref="Normalize">plain form</see>.
    /// </summary>
    public static IReadOnlyList<string> Prefixes(string command, bool powershell = false) =>
        [.. CommandSegments(command, powershell)
            .Select(s => Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 0)
            .Select(words => (words.Length > 1 && SubcommandPattern().IsMatch(words[1]) ? $"{words[0]} {words[1]}" : words[0]) + "*")
            .Select(prefix => powershell ? prefix.ToLowerInvariant() : prefix)
            .Distinct()];

    /// <summary>Whether a command line answers a prompt or switches or ends a session through <c>kc</c>: what only the user should do.</summary>
    public static bool ControlsSessions(string command, bool powershell = false) =>
        CommandSegments(command, powershell).Select(s => Normalize(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Any(words => words.Length > 1 && words[0].Equals("kc", StringComparison.OrdinalIgnoreCase) && words[1] is "answer" or "agent" or "model" or "effort" or "end");

    /// <summary>
    /// The keys "Always allow" remembers a call by: a tool by the places that made it ask, a bash command by each chained command's prefix and those
    /// places. <paramref name="scope"/> tells whose answers they are (the session's own, or those it gives for children).
    /// </summary>
    public static IReadOnlyList<string> RememberKeys(string scope, string tool, string? command, IReadOnlyList<string> prefixes, IReadOnlyList<string> places)
    {
        string where = string.Join("|", places);
        if (command is null) return [$"{scope}{tool}|{where}"];
        return prefixes.Count == 0 ? [$"{scope}bash|{command}"] : [.. prefixes.Select(p => $"{scope}bash|{p}|{where}")];
    }

    public static Permission Stricter(Permission a, Permission b) => (Permission)Math.Max((int)a, (int)b);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, bool), Regex> WildcardCache = new();

    /// <summary><c>*</c> matches any run of characters; everything else literally.</summary>
    public static Regex Wildcard(string pattern, bool ignoreCase = false) =>
        WildcardCache.GetOrAdd((pattern, ignoreCase), key =>
            new Regex("^" + string.Join(".*", key.Item1.Split('*').Select(Regex.Escape)) + "$",
                RegexOptions.Singleline | RegexOptions.CultureInvariant | (key.Item2 ? RegexOptions.IgnoreCase : RegexOptions.None)));

    [GeneratedRegex(@"\d*>&(?:\d+|-)")]
    private static partial Regex FdDuplicationPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex SubcommandPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\$\(|<\(|>\(|@\(|&&|\|\||[;&|`\r\n]")]
    private static partial Regex SeparatorPattern();

    // A PowerShell command can sit in any parenthesis or script block.
    [GeneratedRegex(@"\$\(|<\(|>\(|@\(|&&|\|\||[;&|`\r\n(){}]")]
    private static partial Regex PowerShellSeparatorPattern();
}
