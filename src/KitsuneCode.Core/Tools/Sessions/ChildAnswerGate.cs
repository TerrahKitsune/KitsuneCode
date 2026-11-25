using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Core.Tools.Sessions;

/// <summary>
/// What happens when a coordinator allows a child's permission request or accepts its elicitation: the agent's
/// <c>childPermissions</c> table (the shape of <c>tools</c>, bash patterns included, <c>elicitation</c> for forms) says
/// allow, deny or ask. Ask goes to the coordinator's user through the session's own prompt; Always allow is remembered in
/// the coordinator's session by the same prefix keys as bash. With no table everything asks, and a headless coordinator
/// can't ask, so ask is a no.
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
        if (pending.Details["repeatedCalls"]?.GetValue<int>() is { } times) return await CheckRepeatedCallAsync(childId, pending, times, cancellationToken);
        bool elicitation = pending.Kind == PendingInfo.Elicitation;
        string tool = elicitation ? "elicitation" : (string?)pending.Details["tool"] ?? "";
        string? command = tool == "bash" ? (string?)pending.Details["input"]?["command"] : null;

        var rule = PermissionRules.For(agent.ChildPermissions, tool);
        // The child's own shell decides how its commands are read: PowerShell matches ignore case and nest in parentheses.
        bool powershell = pending.Details["powershell"]?.GetValue<bool>() == true;
        var places = (pending.Details["places"] as JsonArray ?? []).Select(p => (string?)p ?? "").ToList();
        var decision = rule is null ? Permission.Ask : PermissionRules.Decide(rule, command, powershell);
        // The child asked because of a place outside its folder (or a redirect, or .git): a rule that allows the tool does not allow that.
        if (places.Count > 0) decision = PermissionRules.Stricter(decision, Permission.Ask);
        if (decision == Permission.Allow) return Verdict.Allowed;
        if (decision == Permission.Deny) return Verdict.Refused;

        var prefixes = command is null ? [] : PermissionRules.Prefixes(command, powershell);
        var keys = elicitation ? [$"child|elicitation|{(string?)pending.Details["server"]}"]
            : PermissionRules.RememberKeys("child|", tool, command, prefixes, places);
        if (keys.All(permissions.IsAlwaysAllowed)) return Verdict.Allowed;

        string asked = SessionTools.PendingText(pending);
        var input = JsonSerializer.SerializeToElement(new { child = childId, agent = childAgent, asked, coordinatorChose = elicitation ? "accept" : "allow", reason });
        string what = elicitation ? $"{tool} from {(string?)pending.Details["server"]}" : command is null ? tool : string.Join(", ", prefixes.Select(p => $"`{p}`"));
        string remembers = $"a child's {what}{(places.Count > 0 ? $" for {string.Join(", ", places)}" : "")}";
        var answer = await prompt.AskAsync(new PermissionRequest("session_answer", input, "session_answer", remembers), cancellationToken);
        switch (answer)
        {
            case PermissionAnswer.AlwaysAllow:
                foreach (var key in keys) permissions.AlwaysAllow(key);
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
    async Task<Verdict> CheckRepeatedCallAsync(string childId, PendingInfo pending, int times, CancellationToken cancellationToken)
    {
        string tool = (string?)pending.Details["tool"] ?? "";
        string call = $"{childId}|{tool}|{pending.Details["input"]?.ToJsonString()}";
        if (permissions.AllowRepeatOnce(call)) return Verdict.Allowed;
        if (!prompt.CanAsk) return Verdict.UserDenied;
        var input = pending.Details["input"] is { } node ? JsonSerializer.SerializeToElement(node) : default;
        var answer = await prompt.AskAsync(new PermissionRequest(tool, input, $"a child's {tool} call, made {times} times in a row", RepeatedCalls: times), cancellationToken);
        return answer == PermissionAnswer.Deny ? Verdict.UserDenied : Verdict.Allowed;
    }
}
