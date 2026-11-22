using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

public enum PermissionAnswer { AllowOnce, AlwaysAllow, Deny }

/// <summary>A tool call that needs the user's approval, and why.</summary>
public sealed record PermissionRequest(string Tool, JsonElement Input, string Reason);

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
public sealed class SessionPermissions
{
    readonly HashSet<string> _alwaysAllowed = [];
    string? _lastCall;
    int _repeats;

    public bool IsAlwaysAllowed(string key) { lock (_alwaysAllowed) return _alwaysAllowed.Contains(key); }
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
public static class PermissionRules
{
    /// <summary>The entry for a tool: its exact name, else the most specific wildcard. Null means not listed.</summary>
    public static ToolPermission? For(IReadOnlyDictionary<string, ToolPermission> tools, string tool)
    {
        if (tools.TryGetValue(tool, out var exact)) return exact;
        return tools.Where(t => t.Key.Contains('*') && Wildcard(t.Key).IsMatch(tool))
            .OrderByDescending(t => t.Key.Length).Select(t => t.Value).FirstOrDefault();
    }

    /// <summary>A permission for one call: deny patterns win, then allow, then ask, else the default.</summary>
    public static Permission Decide(ToolPermission permission, string? command)
    {
        if (command is not null)
        {
            if (permission.Deny.Any(p => Wildcard(p).IsMatch(command))) return Permission.Deny;
            if (permission.Allow.Any(p => Wildcard(p).IsMatch(command))) return Permission.Allow;
            if (permission.Ask.Any(p => Wildcard(p).IsMatch(command))) return Permission.Ask;
        }
        return permission.Default;
    }

    public static Permission Stricter(Permission a, Permission b) => (Permission)Math.Max((int)a, (int)b);

    /// <summary><c>*</c> matches any run of characters; everything else literally.</summary>
    public static Regex Wildcard(string pattern) =>
        new("^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
}
