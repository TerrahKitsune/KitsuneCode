using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace KitsuneCode.Core.Config;

/// <summary>A secret (a pasted API key, an MCP server's tokens) written to a file only the current user can read: the Windows ACL for that user alone, mode 600 on Linux.</summary>
public static class KeyFile
{
    public static void Write(string path, string key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // The file is created with its permissions, so the key is never in a file others can read, not even for a moment.
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var stream = CreateOwnerOnly(path);
        stream.Write(new UTF8Encoding(false).GetBytes(key.Trim()));
    }

    /// <summary>Creates <paramref name="path"/>, which must not exist yet, readable and writable by the current user only.</summary>
    internal static FileStream CreateOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            return FileSystemAclExtensions.Create(new FileInfo(path), FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
        }
        return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    }
}
