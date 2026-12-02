using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>What "Always allow" has granted: tools that no longer ask, and folders (with everything below them) outside the project that no longer ask for any tool.</summary>
public sealed class PermissionGrants(PermissionGrants? parent = null)
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _tools = [];
    private readonly List<string> _folders = [];

    /// <summary>Whether the tool was granted here, or by the session this one belongs to (a sub-agent's parent).</summary>
    public bool IsToolGranted(string tool)
    {
        lock (_gate)
        {
            if (_tools.Contains(tool))
            {
                return true;
            }
        }

        return parent?.IsToolGranted(tool) ?? false;
    }

    public void GrantTool(string tool)
    {
        lock (_gate)
        {
            _tools.Add(tool);
        }
    }

    /// <summary>Whether <paramref name="path"/> is in a granted folder, here or in the parent's grants.</summary>
    public bool IsFolderGranted(string path)
    {
        string[] folders;
        lock (_gate)
        {
            folders = [.. _folders];
        }

        return folders.Any(f => ToolPaths.IsInside(path, f)) || (parent?.IsFolderGranted(path) ?? false);
    }

    public void GrantFolder(string folder)
    {
        lock (_gate)
        {
            if (!_folders.Any(f => f.Equals(folder, ToolPaths.PathComparison)))
            {
                _folders.Add(folder);
            }
        }
    }
}
