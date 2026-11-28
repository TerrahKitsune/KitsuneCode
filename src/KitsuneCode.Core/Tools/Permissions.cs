using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

public enum PermissionAnswer { AllowOnce, AlwaysAllow, Deny }

/// <summary>
/// A tool call that needs the user's approval, and why. <paramref name="Remembers"/> is what "Always allow" will remember (null: nothing, so
/// there is no such answer); <paramref name="Places"/> are the folders outside the project that made it ask, which "Always allow" grants.
/// <paramref name="RepeatedCalls"/> marks the request that the model made the same call that many times in a row and was told to stop:
/// it is answered with allow or deny only. <paramref name="InGit"/> marks a write inside a <c>.git</c> folder.
/// </summary>
public sealed record PermissionRequest(string Tool, JsonElement Input, string Reason, string? Remembers = null, IReadOnlyList<string>? Places = null, string? WorkingFolder = null, int? RepeatedCalls = null, bool InGit = false);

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

/// <summary>What "Always allow" has granted: tools that no longer ask, and folders (with everything below them) outside the project that no longer ask for any tool.</summary>
public sealed class PermissionGrants(PermissionGrants? parent = null)
{
    readonly Lock _gate = new();
    readonly HashSet<string> _tools = [];
    readonly List<string> _folders = [];

    /// <summary>Whether the tool was granted here, or by the session this one belongs to (a sub-agent's parent).</summary>
    public bool IsToolGranted(string tool)
    {
        lock (_gate)
            if (_tools.Contains(tool)) return true;
        return parent?.IsToolGranted(tool) ?? false;
    }

    public void GrantTool(string tool) { lock (_gate) _tools.Add(tool); }

    /// <summary>Whether <paramref name="path"/> is in a granted folder, here or in the parent's grants.</summary>
    public bool IsFolderGranted(string path)
    {
        string[] folders;
        lock (_gate) folders = [.. _folders];
        return folders.Any(f => ToolPaths.IsInside(path, f)) || (parent?.IsFolderGranted(path) ?? false);
    }

    public void GrantFolder(string folder)
    {
        lock (_gate)
            if (!_folders.Any(f => f.Equals(folder, ToolPaths.PathComparison))) _folders.Add(folder);
    }
}

/// <summary>What a session remembers about permissions: what "Always allow" granted, the repeat guard's count, and the grants it gives for its children.</summary>
public sealed class SessionPermissions(SessionPermissions? parent = null)
{
    readonly Lock _repeatGate = new();
    readonly HashSet<string> _repeatsAllowedFor = [];
    string? _lastCall;
    int _repeats;

    /// <summary>The grants of this session; a sub-agent sees its spawner's too.</summary>
    public PermissionGrants Grants { get; } = new(parent?.Grants);

    /// <summary>What a coordinator granted with "Always allow" for all of its children's requests.</summary>
    public PermissionGrants ChildGrants { get; } = new();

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

/// <summary>
/// What a call needs: <see cref="Outcome"/> is allow (run it), ask or deny. A call can ask for more than one reason; it gets one prompt.
/// <see cref="Folders"/> are the places outside the project that "Always allow" would grant.
/// </summary>
public sealed record CallDecision(Permission Outcome, bool ToolAsks, bool FolderAsks, IReadOnlyList<string> Folders)
{
    /// <summary>What "Always allow" remembers for this call: the folders when a place outside the project made it ask (so the tool asks again on its next call), else the tool; nothing for a <c>.git</c> write alone.</summary>
    public void Remember(PermissionGrants grants, string tool)
    {
        if (FolderAsks) foreach (var folder in Folders) grants.GrantFolder(folder);
        else if (ToolAsks) grants.GrantTool(tool);
    }

    /// <summary>The words for what "Always allow" remembers, or null when it remembers nothing.</summary>
    public string? Remembers(string tool) =>
        FolderAsks ? $"the folder{(Folders.Count > 1 ? "s" : "")} {string.Join(", ", Folders)} (and everything below {(Folders.Count > 1 ? "them" : "it")}), for every tool"
        : ToolAsks ? $"the {tool} tool"
        : null;
}

/// <summary>The one decision for a call, used by an agent's own gate and by a coordinator answering for its child.</summary>
public static class PermissionDecision
{
    /// <summary>
    /// A tool on <c>allow</c> runs unless a place is outside the project, in which case <paramref name="externalPaths"/> decides; a tool on
    /// <c>ask</c> asks until its tool is granted; a write inside <c>.git</c> always asks; <c>deny</c> is deny. <paramref name="outsideFolders"/>
    /// are the folders outside the project, granted ones already left out.
    /// </summary>
    public static CallDecision Decide(Permission rule, bool toolGranted, Permission externalPaths, IReadOnlyList<string> outsideFolders, bool inGit)
    {
        if (rule is Permission.Deny or Permission.Off || (outsideFolders.Count > 0 && externalPaths == Permission.Deny))
            return new CallDecision(Permission.Deny, false, false, outsideFolders);
        bool toolAsks = rule == Permission.Ask && !toolGranted;
        bool folderAsks = outsideFolders.Count > 0 && externalPaths == Permission.Ask;
        return new CallDecision(toolAsks || folderAsks || inGit ? Permission.Ask : Permission.Allow, toolAsks, folderAsks, outsideFolders);
    }

    /// <summary>The folder a grant covers for a path outside the project: the file's directory, or the folder itself when the path is one.</summary>
    public static string FolderOf(string path) =>
        Directory.Exists(path) ? Path.TrimEndingDirectorySeparator(path) : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
}

/// <summary>How an agent's <c>tools</c> map applies to tool names.</summary>
public static class PermissionRules
{
    /// <summary>The entry for a tool: <c>off</c> when its server's wildcard is, else its exact name, else the most specific wildcard. Null means not listed.</summary>
    public static Permission? For(IReadOnlyDictionary<string, Permission> tools, string tool) =>
        Source(tools, tool) is { } key ? tools[key] : null;

    /// <summary>The key whose entry <see cref="For"/> gives for a tool: the server's <c>off</c> wildcard, the exact name or the most specific wildcard. Null means not listed.</summary>
    public static string? Source(IReadOnlyDictionary<string, Permission> tools, string tool)
    {
        if (OffServer(tools, tool) is { } server) return $"{Mcp.McpServers.ToolPrefix}{server}__*";
        if (tools.ContainsKey(tool)) return tool;
        return tools.Keys.Where(k => k.Contains('*') && Wildcard(k).IsMatch(tool)).OrderByDescending(k => k.Length).FirstOrDefault();
    }

    /// <summary>The server whose <c>mcp__&lt;server&gt;__*</c> entry is <c>off</c> and covers the tool, or null.</summary>
    public static string? OffServer(IReadOnlyDictionary<string, Permission> tools, string tool) =>
        tools.Where(t => t.Value == Permission.Off && ServerOfWildcard(t.Key) is not null && tool.StartsWith(t.Key[..^1], StringComparison.Ordinal))
            .Select(t => ServerOfWildcard(t.Key)).FirstOrDefault();

    /// <summary>The server a <c>mcp__&lt;server&gt;__*</c> key covers (the only kind of key that may be <c>off</c>); null for any other key.</summary>
    public static string? ServerOfWildcard(string key)
    {
        const string Prefix = Mcp.McpServers.ToolPrefix, End = "__*";
        if (!key.StartsWith(Prefix, StringComparison.Ordinal) || !key.EndsWith(End, StringComparison.Ordinal) || key.Length <= Prefix.Length + End.Length) return null;
        string server = key[Prefix.Length..^End.Length];
        return server.Contains('*') ? null : server;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> WildcardCache = new();

    /// <summary><c>*</c> matches any run of characters; everything else literally.</summary>
    public static Regex Wildcard(string pattern) =>
        WildcardCache.GetOrAdd(pattern, p =>
            new Regex("^" + string.Join(".*", p.Split('*').Select(Regex.Escape)) + "$", RegexOptions.Singleline | RegexOptions.CultureInvariant));
}
