using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// What a call needs: <see cref="Outcome"/> is allow (run it), ask or deny. A call can ask for more than one reason; it gets one prompt.
/// <see cref="Folders"/> are the places outside the project that "Always allow" would grant.
/// </summary>
public sealed record CallDecision(Permission Outcome, bool ToolAsks, bool FolderAsks, IReadOnlyList<string> Folders)
{
    /// <summary>What "Always allow" remembers for this call: the folders when a place outside the project made it ask (so the tool asks again on its next call), else the tool; nothing for a <c>.git</c> write alone.</summary>
    public void Remember(PermissionGrants grants, string tool)
    {
        if (FolderAsks)
        {
            foreach (var folder in Folders)
            {
                grants.GrantFolder(folder);
            }
        }
        else if (ToolAsks)
        {
            grants.GrantTool(tool);
        }
    }

    /// <summary>The words for what "Always allow" remembers, or null when it remembers nothing.</summary>
    public string? Remembers(string tool) =>
        FolderAsks ? $"the folder{(Folders.Count > 1 ? "s" : string.Empty)} {string.Join(", ", Folders)} (and everything below {(Folders.Count > 1 ? "them" : "it")}), for every tool" : ToolAsks ? $"the {tool} tool" : null;
}
