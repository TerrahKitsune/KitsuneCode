using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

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
        {
            return new CallDecision(Permission.Deny, false, false, outsideFolders);
        }

        bool toolAsks = rule == Permission.Ask && !toolGranted;
        bool folderAsks = outsideFolders.Count > 0 && externalPaths == Permission.Ask;
        return new CallDecision(toolAsks || folderAsks || inGit ? Permission.Ask : Permission.Allow, toolAsks, folderAsks, outsideFolders);
    }

    /// <summary>The folder a grant covers for a path outside the project: the file's directory, or the folder itself when the path is one.</summary>
    public static string FolderOf(string path) =>
        Directory.Exists(path) ? Path.TrimEndingDirectorySeparator(path) : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? path;
}
