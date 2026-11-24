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
        bool elicitation = pending.Kind == PendingInfo.Elicitation;
        string tool = elicitation ? "elicitation" : (string?)pending.Details["tool"] ?? "";
        string? command = tool == "bash" ? (string?)pending.Details["input"]?["command"] : null;

        var rule = PermissionRules.For(agent.ChildPermissions, tool);
        var decision = rule is null ? Permission.Ask : PermissionRules.Decide(rule, command);
        if (decision == Permission.Allow) return Verdict.Allowed;
        if (decision == Permission.Deny) return Verdict.Refused;

        // The same keys as GatedToolBox's always-allow: a tool by the places that made it ask, bash by each chained command's prefix and those places.
        var places = (pending.Details["places"] as JsonArray ?? []).Select(p => (string?)p ?? "").ToList();
        var prefixes = command is null ? [] : PermissionRules.Prefixes(command);
        var keys = elicitation ? [$"child|elicitation|{(string?)pending.Details["server"]}"]
            : command is null ? [$"child|{tool}|{string.Join("|", places)}"]
            : prefixes.Count == 0 ? [$"child|bash|{command}"]
            : prefixes.Select(p => $"child|bash|{p}|{string.Join("|", places)}").ToList();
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
}
