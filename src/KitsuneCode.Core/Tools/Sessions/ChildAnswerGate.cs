using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Core.Tools.Sessions;

/// <summary>
/// What happens when a coordinator allows a child's permission request or accepts its elicitation: the agent's
/// <c>childPermissions</c> table (the shape of <c>tools</c>, <c>elicitation</c> for forms) says
/// allow, deny or ask, decided as the child's own gate decides (a place outside the child's project or a write in .git asks whatever the table
/// says). Ask goes to the coordinator's user through the session's own prompt; Always allow grants the tool, or the folder, for all of the
/// coordinator's children. With no table everything asks, and a headless coordinator can't ask, so ask is a no.
/// </summary>
public sealed class ChildAnswerGate(AgentConfig agent, IPermissionPrompt prompt, SessionPermissions permissions)
{
    public enum Verdict
    {
        /// <summary>The answer may go to the child.</summary>
        Allowed,

        /// <summary><c>childPermissions</c> denies it: the answer is not sent and the coordinator is told.</summary>
        Refused,

        /// <summary>The user was asked and said no: the child gets a no, and the coordinator is told.</summary>
        UserDenied,
    }

    public async Task<Verdict> CheckAsync(string childId, string? childAgent, PendingInfo pending, string? reason, CancellationToken cancellationToken)
    {
        if (pending.Details["repeatedCalls"]?.GetValue<int>() is { } times)
        {
            return await CheckRepeatedCallAsync(childId, pending, times, cancellationToken);
        }

        bool elicitation = pending.Kind == PendingInfo.Elicitation;
        string tool = elicitation ? "elicitation" : (string?)pending.Details["tool"] ?? string.Empty;

        // childPermissions has one entry for forms, but what "Always allow" grants is per server.
        string server = (string?)pending.Details["server"] ?? string.Empty;
        string granted = elicitation ? $"elicitation:{server}" : tool;

        // The same decision as the child's own gate, with childPermissions as the table; the child asked about its places and .git, so they count as asked.
        var grants = permissions.ChildGrants;
        var places = (pending.Details["places"] as JsonArray ?? []).Select(p => (string?)p ?? string.Empty).Where(p => !grants.IsFolderGranted(p)).ToList();
        bool inGit = pending.Details["inGit"]?.GetValue<bool>() == true;
        var decision = PermissionDecision.Decide(PermissionRules.For(agent.ChildPermissions, tool) ?? Permission.Ask, grants.IsToolGranted(granted), Permission.Ask, places, inGit);
        if (decision.Outcome == Permission.Allow)
        {
            return Verdict.Allowed;
        }

        if (decision.Outcome == Permission.Deny)
        {
            return Verdict.Refused;
        }

        string asked = SessionTools.PendingText(pending);
        var input = JsonSerializer.SerializeToElement(new { child = childId, agent = childAgent, asked, coordinatorChose = elicitation ? "accept" : "allow", reason });
        string? what = elicitation && decision.ToolAsks && !decision.FolderAsks ? $"forms from MCP server {server}" : decision.Remembers(tool);
        string? remembers = what is null ? null : $"{what}, for all of this session's children";
        var answer = await prompt.AskAsync(new PermissionRequest("session_answer", input, "session_answer", remembers), cancellationToken);
        switch (answer)
        {
            case PermissionAnswer.AlwaysAllow:
                decision.Remember(grants, granted);
                return Verdict.Allowed;
            case PermissionAnswer.AllowOnce:
                return Verdict.Allowed;
            default:
                return Verdict.UserDenied;
        }
    }

    /// <summary>
    /// A child's repeated call: the coordinator may allow it once for a given call (same tool and arguments) without the user. A second allow
    /// for the same call goes to the user's prompt, and is a no where nobody can answer. Denying is always possible and needs no check.
    /// </summary>
    private async Task<Verdict> CheckRepeatedCallAsync(string childId, PendingInfo pending, int times, CancellationToken cancellationToken)
    {
        string tool = (string?)pending.Details["tool"] ?? string.Empty;
        string call = $"{childId}|{tool}|{pending.Details["input"]?.ToJsonString()}";
        if (permissions.AllowRepeatOnce(call))
        {
            return Verdict.Allowed;
        }

        if (!prompt.CanAsk)
        {
            return Verdict.UserDenied;
        }

        var input = pending.Details["input"] is { } node ? JsonSerializer.SerializeToElement(node) : default;
        var answer = await prompt.AskAsync(new PermissionRequest(tool, input, $"a child's {tool} call, made {times} times in a row", RepeatedCalls: times), cancellationToken);
        return answer == PermissionAnswer.Deny ? Verdict.UserDenied : Verdict.Allowed;
    }
}
