using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// An agent's tools with its permissions applied: only listed tools are offered; each call passes the repeat guard,
/// the tool's allow/ask/deny (bash patterns included) and <c>externalPaths</c>; results are cut to the output limits.
/// </summary>
public sealed class GatedToolBox(
    AgentConfig agent, Func<IEnumerable<ITool>> available, SessionPermissions session, IPermissionPrompt prompt,
    Func<CancellationToken, Task>? prepare = null, IReadOnlyList<string>? readableFolders = null, Func<string, bool>? childScratchpad = null) : ToolBox(available)
{
    readonly Func<string, bool>? _childScratchpad = childScratchpad;
    readonly AgentConfig _agent = agent;
    readonly SessionPermissions _session = session;
    readonly IPermissionPrompt _prompt = prompt;

    public GatedToolBox(AgentConfig agent, IEnumerable<ITool> available, SessionPermissions session, IPermissionPrompt prompt)
        : this(agent, () => available, session, prompt) { }

    readonly IReadOnlyList<string> _readableFolders = readableFolders ?? [];

    protected override IEnumerable<ITool> Offered =>
        base.Offered.Where(t => t is Skills.IImplicitTool || PermissionRules.For(_agent.Tools, t.Name) is not null);

    public override Task PrepareAsync(CancellationToken cancellationToken) => prepare?.Invoke(cancellationToken) ?? Task.CompletedTask;

    public override async Task<ToolResult> RunAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        if (Find(tool) is not { } implementation)
            return await base.RunAsync(tool, input, context, cancellationToken);

        if (_agent.RepeatLimit > 0 && await RefuseRepeatAsync(tool, input, context, cancellationToken) is { } repeated) return repeated;

        ToolResult? refusal;
        try { refusal = await CheckPermissionAsync(implementation, input, context, cancellationToken); }
        catch (ToolArgumentException e) { return ToolResult.Error(e.Message); }
        if (refusal is not null) return refusal;

        ToolResult result;
        try { result = await implementation.ExecuteAsync(input, context, cancellationToken); }
        catch (ToolArgumentException e) { return ToolResult.Error(e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Error($"{tool} failed: {e.Message}");
        }
        return implementation is ReadTool ? result : OutputTruncator.Apply(result, _agent.Output, context.SessionLogDir, context.CallId);
    }

    /// <summary>
    /// The repeat guard, in two stages. At the limit the model is told; if it makes the same call again anyway, the user is asked
    /// (Allow starts the guard over), and where nobody can be asked the run ends as the limit <c>repeatLimit</c>. Null lets the call on.
    /// </summary>
    async Task<ToolResult?> RefuseRepeatAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        int repeats = _session.CountRepeat(tool, input);
        if (repeats < _agent.RepeatLimit) return null;
        if (repeats == _agent.RepeatLimit)
            return ToolResult.Deny($"Denied: this {tool} call is identical to the previous {_agent.RepeatLimit} in a row. It will not give a different result; try another approach. If you are waiting for something, wait longer in a single call.");

        if (!_prompt.CanAsk) throw new Agent.LimitReachedException("repeatLimit");
        int times = repeats + 1;
        string reason = $"the same {tool} call {times} times in a row, after being told to stop";
        switch (await _prompt.AskAsync(new PermissionRequest(tool, input, reason, WorkingFolder: context.WorkingFolder, RepeatedCalls: times), cancellationToken))
        {
            case PermissionAnswer.Deny:
                return ToolResult.Deny($"The user refused this call: the same {tool} call has been made {times} times in a row. Do not repeat it; try a different approach or explain what is blocking you.");
            default:
                _session.ResetRepeats();
                return null;
        }
    }

    /// <summary>Inside: the working folder, the session's scratchpad, and the scratchpad of a session this one started.</summary>
    bool IsInside(string path, ToolContext context) =>
        ToolPaths.IsInside(path, context.WorkingFolder) || (context.ScratchDir is { } scratch && ToolPaths.IsInside(path, scratch)) || (_childScratchpad?.Invoke(path) ?? false);

    // The session log folder and skill folders are readable, not writable, outside the working folder.
    static bool ReadsOnly(ITool tool) => tool is ReadTool or GlobTool or GrepTool or ListTool;

    static string ResolveWorkdir(string workdir, string workingFolder)
    {
        try { return ToolPaths.Resolve(workdir, workingFolder); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new ToolArgumentException($"Invalid workdir: {workdir}"); }
    }

    async Task<ToolResult?> CheckPermissionAsync(ITool tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        if (tool is Skills.IImplicitTool) return null;
        var rule = PermissionRules.For(_agent.Tools, tool.Name)!;
        string? command = tool is BashTool ? ToolArgs.OptionalString(input, "command") : null;
        bool powershell = tool is BashTool { Shell: ShellKind.PowerShell };
        var permission = PermissionRules.Decide(rule, command, powershell);
        string reason = command is null ? tool.Name : $"bash: {command}";

        string? workdir = tool is BashTool && ToolArgs.OptionalString(input, "workdir") is { } dir ? ResolveWorkdir(dir, context.WorkingFolder) : null;
        var scan = tool is BashTool bash && command is not null
            ? BashPathGuard.Scan(command, context.WorkingFolder, context.ScratchDir, bash.Shell, workdir)
            : BashPathScan.None;
        var outside = tool is IPathTool paths
            ? paths.Paths(input, context.WorkingFolder)
                .Where(p => !IsInside(p, context)
                    && !(ReadsOnly(tool) && (ToolPaths.IsInside(p, context.SessionLogDir) || _readableFolders.Any(f => ToolPaths.IsInside(p, f))))).ToList()
            : [.. scan.Outside];
        if (workdir is not null && !IsInside(workdir, context) && !outside.Contains(workdir)) outside.Insert(0, workdir);
        if (outside.Count > 0)
        {
            permission = PermissionRules.Stricter(permission, _agent.ExternalPaths);
            reason += $" (outside the working folder: {string.Join(", ", outside)})";
        }
        if (scan.Unresolvable.Count > 0)
        {
            // Not knowing where it writes means it might be outside the folder, which is what externalPaths governs.
            permission = PermissionRules.Stricter(permission, _agent.ExternalPaths);
            reason += $" (names a place that can't be checked: {string.Join(", ", scan.Unresolvable)})";
        }
        if (scan.Writes.Count > 0 && rule.Default != Permission.Allow)
        {
            // A redirect writes a file the write tools would have asked about, and a remembered command must not cover it.
            permission = PermissionRules.Stricter(permission, Permission.Ask);
            reason += $" (writes {string.Join(", ", scan.Writes)} through a redirect)";
        }
        var gitPlaces = tool is IPathTool gitPaths && !ReadsOnly(tool) ? gitPaths.Paths(input, context.WorkingFolder).Where(ToolPaths.IsInGitFolder).ToList() : [];
        if (gitPlaces.Count > 0)
        {
            // Git runs what its config and hooks name, so a file there is code that runs later.
            permission = PermissionRules.Stricter(permission, Permission.Ask);
            reason += " (inside a .git folder)";
        }

        bool controlsSessions = command is not null && PermissionRules.ControlsSessions(command, powershell);
        if (controlsSessions) permission = PermissionRules.Stricter(permission, Permission.Ask); // approving a prompt is the user's to do, whatever a pattern or an earlier answer says

        if (permission == Permission.Allow) return null;
        if (permission == Permission.Deny) return ToolResult.Deny($"Permission denied: the agent's configuration does not allow {reason}.");

        // Always allow remembers a bash command by the prefix of each chained command, plus whatever made it ask.
        var places = outside.Concat(scan.Unresolvable).Concat(scan.Writes.Select(w => $">{w}")).Concat(gitPlaces).ToList();
        var prefixes = command is null ? [] : PermissionRules.Prefixes(command, powershell);
        var keys = PermissionRules.RememberKeys("", tool.Name, command, prefixes, places);
        if (!controlsSessions && keys.All(_session.IsAlwaysAllowed)) return null;
        string? remembers = command is null ? null
            : string.Join(", ", prefixes.Select(p => $"`{p}`")) + (places.Count > 0 ? $" for {string.Join(", ", places)}" : "");
        switch (await _prompt.AskAsync(new PermissionRequest(tool.Name, input, reason, remembers, places, powershell, context.WorkingFolder), cancellationToken))
        {
            case PermissionAnswer.AlwaysAllow:
                foreach (var key in keys) _session.AlwaysAllow(key);
                return null;
            case PermissionAnswer.AllowOnce:
                return null;
            default:
                return ToolResult.Deny(_prompt is DenyingPermissionPrompt
                    ? $"Permission denied: {reason} needs the user's approval, which a headless run can't ask for."
                    : $"Permission denied: the user declined {reason}.");
        }
    }
}
