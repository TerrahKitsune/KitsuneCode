using KitsuneCode.Core.Config;
using Microsoft.Win32;

namespace KitsuneCode.Core.Setup;

/// <summary>
/// On Linux, finds bash on the PATH. On Windows it finds Git for Windows' bash, else falls back to Windows PowerShell
/// 5.1. Bash is never looked up on the Windows PATH, so
/// WSL's <c>System32\bash.exe</c> and its <c>WindowsApps</c> alias are never picked. Git's launcher
/// <c>&lt;root&gt;\bin\bash.exe</c> is used because it sets up the PATH for <c>/usr/bin</c> and <c>/mingw64/bin</c>.
/// </summary>
public static class ShellDetector
{
    public interface IShellProbe
    {
        IEnumerable<string> PathDirectories { get; }
        string? RegistryInstallPath { get; }
        IEnumerable<string> StandardRoots { get; }

        bool FileExists(string path);
    }

    public static string PowerShellPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

    public static ShellConfig Detect() =>
        OperatingSystem.IsWindows() ? Detect(new SystemProbe()) : DetectUnix(PathDirectories(Path.PathSeparator), File.Exists);

    /// <summary>On Linux: <c>bash</c> from the <c>PATH</c> (split on <c>:</c>), else <c>/bin/bash</c>. PowerShell is never picked.</summary>
    public static ShellConfig DetectUnix(IEnumerable<string> pathDirectories, Func<string, bool> fileExists)
    {
        foreach (var dir in pathDirectories)
        {
            if (fileExists(Path.Combine(dir, "bash")))
            {
                return new ShellConfig { Kind = ShellKind.Bash, Path = Path.Combine(dir, "bash") };
            }
        }

        return new ShellConfig { Kind = ShellKind.Bash, Path = "/bin/bash" };
    }

    public static ShellConfig Detect(IShellProbe probe)
    {
        foreach (var root in CandidateRoots(probe))
        {
            string bash = Path.Combine(root, "bin", "bash.exe");
            if (probe.FileExists(bash))
            {
                return new ShellConfig { Kind = ShellKind.Bash, Path = bash };
            }
        }
        return new ShellConfig { Kind = ShellKind.PowerShell, Path = PowerShellPath };
    }

    private static string[] PathDirectories(char separator) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> CandidateRoots(IShellProbe probe)
    {
        foreach (var dir in probe.PathDirectories)
        {
            if (!probe.FileExists(Path.Combine(dir, "git.exe")))
            {
                continue;
            }

            var full = Path.TrimEndingDirectorySeparator(dir);
            string name = Path.GetFileName(full);
            string? parent = Path.GetDirectoryName(full);
            if (parent is null)
            {
                continue;
            }

            if (name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
            {
                yield return parent;
            }
            else if (name.Equals("bin", StringComparison.OrdinalIgnoreCase))
            {
                yield return parent;
                if (Path.GetFileName(parent).Equals("mingw64", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(parent) is { } root)
                {
                    yield return root;
                }
            }
        }
        if (probe.RegistryInstallPath is { } installed)
        {
            yield return installed;
        }

        foreach (var root in probe.StandardRoots)
        {
            yield return root;
        }
    }

    private sealed class SystemProbe : IShellProbe
    {
        public IEnumerable<string> PathDirectories => ShellDetector.PathDirectories(';');

        public string? RegistryInstallPath =>
            OperatingSystem.IsWindows()
                ? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\GitForWindows", "InstallPath", null) as string
                : null;

        public IEnumerable<string> StandardRoots =>
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git"),
        ];

        public bool FileExists(string path) => File.Exists(path);
    }
}
