using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Core.Tools.Commands;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// An agent's tools with its permissions applied: only tools that are not denied are offered; each call passes the repeat guard, the tool's
/// allow/ask/deny and <c>externalPaths</c> (for the paths of the file tools, a bash <c>workdir</c> and the <c>path</c> arguments of the agent's
/// commands, the only ones kc knows are paths); results are cut to the output limits. A command is always allowed, but its paths are checked.
/// </summary>
public sealed class GatedToolBox(
    AgentConfig agent,
    Func<IEnumerable<ITool>> available,
    SessionPermissions session,
    IPermissionPrompt prompt,
    Func<CancellationToken, Task>? prepare = null,
    IReadOnlyList<string>? readableFolders = null,
    Func<string, bool>? childScratchpad = null,
    Action<string>? notify = null) : ToolBox(available)
{
    private static readonly HashSet<string> ReadOnlyTools = [new ReadTool(new FileReadTracker(), 0).Name, new ListTool().Name, new GlobTool().Name, new GrepTool().Name];

    private readonly Func<string, bool>? _childScratchpad = childScratchpad;
    private readonly AgentConfig _agent = agent;
    private readonly SessionPermissions _session = session;
    private readonly IPermissionPrompt _prompt = prompt;

    private readonly IReadOnlyList<string> _readableFolders = readableFolders ?? [];
    private readonly HashSet<string> _leftOut = [];

    private Dictionary<string, CommandTool>? _commands;

    public GatedToolBox(AgentConfig agent, IEnumerable<ITool> available, SessionPermissions session, IPermissionPrompt prompt)
        : this(agent, () => available, session, prompt)
    {
    }

    protected override IEnumerable<ITool> Offered =>
        base.Offered.Where(t => t is Skills.IImplicitTool || PermissionRules.For(_agent.Tools, t.Name) is Permission.Allow or Permission.Ask)
            .Concat(Commands.Values.Where(IsUsable));

    private Dictionary<string, CommandTool> Commands => _commands ??= _agent.Commands.ToDictionary(c => c.Key, c => new CommandTool(c.Key, c.Value, Wrapped));

    public override async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (prepare is not null)
        {
            await prepare(cancellationToken);
        }

        LeaveOutCommandsMissingTheirMcpTool();
    }

    public override async Task<ToolResult> RunAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        // An off tool is not offered, but a call from earlier in the conversation still names it.
        if (PermissionRules.OffServer(_agent.Tools, Commands.TryGetValue(tool, out var command) ? command.Wraps : tool) is { } offServer)
        {
            return ToolResult.Error($"{tool} is offline: the {offServer} server is off for this agent.");
        }

        if (Find(tool) is not { } implementation)
        {
            return await base.RunAsync(tool, input, context, cancellationToken);
        }

        if (_agent.RepeatLimit > 0 && await RefuseRepeatAsync(tool, input, context, cancellationToken) is { } repeated)
        {
            return repeated;
        }

        if (implementation is IMaybeUnavailableTool { Unavailable: { } unavailable })
        {
            return ToolResult.Error(unavailable);
        }

        ToolResult? refusal;
        try
        {
            refusal = await CheckPermissionAsync(implementation, input, context, cancellationToken);
        }
        catch (ToolArgumentException e)
        {
            return ToolResult.Error(e.Message);
        }
        if (refusal is not null)
        {
            return refusal;
        }

        ToolResult result;
        try
        {
            result = await implementation.ExecuteAsync(input, context, cancellationToken);
        }
        catch (ToolArgumentException e)
        {
            return ToolResult.Error(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Error($"{tool} failed: {e.Message}");
        }
        return implementation is ReadTool ? result : OutputTruncator.Apply(result, _agent.Output, context.SessionLogDir, context.CallId);
    }

    // The session log folder and skill folders are readable, not writable, outside the working folder. A command follows the tool it wraps.
    private static bool ReadsOnly(ITool tool) =>
        tool is ReadTool or GlobTool or GrepTool or ListTool
        || (tool is CommandTool { Wraps: var wrapped } && ReadOnlyTools.Contains(wrapped));

    private static string ResolveWorkdir(string workdir, string workingFolder)
    {
        try
        {
            return ToolPaths.Resolve(workdir, workingFolder);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ToolArgumentException($"Invalid workdir: {workdir}");
        }
    }

    /// <summary>The tool a command wraps, whatever the agent's <c>tools</c> say about it: a command is how a tool that is not offered still runs.</summary>
    private ITool? Wrapped(string name) => base.Offered.FirstOrDefault(t => t.Name == name);

    private bool IsUsable(CommandTool command) =>
        !_leftOut.Contains(command.Name) && Wrapped(command.Wraps) is not null && PermissionRules.OffServer(_agent.Tools, command.Wraps) is null;

    /// <summary>Whether an MCP tool exists is known once its server has connected: a command whose tool the server lacks, or whose parameters the tool lacks, is left out with a warning.</summary>
    private void LeaveOutCommandsMissingTheirMcpTool()
    {
        foreach (var command in Commands.Values.Where(c => c.Wraps.StartsWith(Mcp.McpServers.ToolPrefix, StringComparison.Ordinal) && !_leftOut.Contains(c.Name)))
        {
            int end = command.Wraps.IndexOf("__", Mcp.McpServers.ToolPrefix.Length, StringComparison.Ordinal);
            string server = end < 0 ? command.Wraps : command.Wraps[..(end + 2)];
            if (!base.Offered.Any(t => t.Name.StartsWith(server, StringComparison.Ordinal)))
            {
                continue;
            }

            string? problem = Wrapped(command.Wraps) is not { } tool
                ? $"the MCP tool {command.Wraps} does not exist"
                : _agent.Commands[command.Name].Parameters.Keys
                    .Where(p => !CommandCheck.ParameterNames(tool.Parameters).Contains(p))
                    .Select(p => $"the tool {command.Wraps} has no parameter '{p}'")
                    .FirstOrDefault();
            if (problem is null)
            {
                continue;
            }

            _leftOut.Add(command.Name);
            notify?.Invoke($"{_agent.File ?? _agent.Name}: commands.{command.Name}: {problem}");
        }
    }

    /// <summary>
    /// The repeat guard, in two stages. At the limit the model is told; if it makes the same call again anyway, the user is asked
    /// (Allow starts the guard over), and where nobody can be asked the run ends as the limit <c>repeatLimit</c>. Null lets the call on.
    /// </summary>
    private async Task<ToolResult?> RefuseRepeatAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        int repeats = _session.CountRepeat(tool, input);
        if (repeats < _agent.RepeatLimit)
        {
            return null;
        }

        if (repeats == _agent.RepeatLimit)
        {
            return ToolResult.Deny($"Denied: this {tool} call is identical to the previous {_agent.RepeatLimit} in a row. It will not give a different result; try another approach. If you are waiting for something, wait longer in a single call.");
        }

        if (!_prompt.CanAsk)
        {
            throw new Agent.LimitReachedException("repeatLimit");
        }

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

    /// <summary>
    /// Inside: the working folder, the session's scratchpad, the scratchpad of a session this one started, and the folders "Always allow"
    /// granted. The one definition, for every tool.
    /// </summary>
    private bool IsInside(string path, ToolContext context) =>
        ToolPaths.IsInside(path, context.WorkingFolder) || (context.ScratchDir is { } scratch && ToolPaths.IsInside(path, scratch))
        || (_childScratchpad?.Invoke(path) ?? false) || _session.Grants.IsFolderGranted(path);

    /// <summary>
    /// Only what kc knows is a path is checked: the path arguments of the file tools and a bash <c>workdir</c>. The text of a bash command
    /// and the arguments of an MCP tool are not read for paths at all, so for them the tool's value is the whole rule.
    /// </summary>
    private async Task<ToolResult?> CheckPermissionAsync(ITool tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        if (tool is Skills.IImplicitTool)
        {
            return null;
        }

        var rule = tool is CommandTool ? Permission.Allow : PermissionRules.For(_agent.Tools, tool.Name) ?? Permission.Deny;
        string? command = tool is BashTool ? ToolArgs.OptionalString(input, "command") : null;
        string reason = command is not null ? $"bash: {command}" : tool is CommandTool commandTool ? commandTool.Describe(input) : tool.Name;

        var outside = tool is IPathTool paths
            ? paths.Paths(input, context.WorkingFolder)
                .Where(p => !IsInside(p, context) && !(ReadsOnly(tool) && (ToolPaths.IsInside(p, context.SessionLogDir) || _readableFolders.Any(f => ToolPaths.IsInside(p, f))))).ToList()
            : [];
        if (tool is BashTool && ToolArgs.OptionalString(input, "workdir") is { } dir && ResolveWorkdir(dir, context.WorkingFolder) is var workdir && !IsInside(workdir, context))
        {
            outside.Insert(0, workdir);
        }

        var folders = outside.Select(PermissionDecision.FolderOf).Distinct().ToList();

        // Git runs what its config and hooks name, so a file there is code that runs later.
        bool inGit = tool is IPathTool gitPaths && !ReadsOnly(tool) && gitPaths.Paths(input, context.WorkingFolder).Any(ToolPaths.IsInGitFolder);

        var decision = PermissionDecision.Decide(rule, _session.Grants.IsToolGranted(tool.Name), _agent.ExternalPaths, folders, inGit);
        if (outside.Count > 0)
        {
            reason += $" (outside the working folder: {string.Join(", ", outside)})";
        }

        if (inGit)
        {
            reason += " (inside a .git folder)";
        }

        if (decision.Outcome == Permission.Allow)
        {
            return null;
        }

        if (decision.Outcome == Permission.Deny)
        {
            return ToolResult.Deny($"Permission denied: the agent's configuration does not allow {reason}.");
        }

        if (!_prompt.CanAsk)
        {
            return ToolResult.Deny($"Permission denied: {reason} needs the user's approval, and nobody is attached to give it. Work inside the project and its scratchpad, or say what you need so the user can arrange it.");
        }

        switch (await _prompt.AskAsync(new PermissionRequest(tool.Name, input, reason, decision.Remembers(tool.Name), folders, context.WorkingFolder, InGit: inGit), cancellationToken))
        {
            case PermissionAnswer.AlwaysAllow:
                decision.Remember(_session.Grants, tool.Name);
                return null;
            case PermissionAnswer.AllowOnce:
                return null;
            default:
                return ToolResult.Deny($"Permission denied: the user declined {reason}.");
        }
    }
}
