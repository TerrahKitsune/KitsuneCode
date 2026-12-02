using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Setup;

public class ShellDetectorTests
{
    [Fact]
    public void Git_on_the_path_gives_the_launcher_bash()
    {
        OnlyOn.Windows();
        var probe = new Probe(
            [@"C:\Windows\System32", @"D:\Tools\Git\cmd"],
            null,
            [@"C:\Windows\System32\bash.exe", @"D:\Tools\Git\cmd\git.exe", @"D:\Tools\Git\bin\bash.exe"]);
        var shell = ShellDetector.Detect(probe);
        Assert.Equal(ShellKind.Bash, shell.Kind);
        Assert.Equal(@"D:\Tools\Git\bin\bash.exe", shell.Path);
    }

    [Fact]
    public void Wsl_bash_alone_is_never_picked()
    {
        var probe = new Probe(
            [@"C:\Windows\System32", @"C:\Users\u\AppData\Local\Microsoft\WindowsApps"],
            null,
            [@"C:\Windows\System32\bash.exe", @"C:\Users\u\AppData\Local\Microsoft\WindowsApps\bash.exe"]);
        var shell = ShellDetector.Detect(probe);
        Assert.Equal(ShellKind.PowerShell, shell.Kind);
        Assert.EndsWith(@"WindowsPowerShell\v1.0\powershell.exe", shell.Path);
    }

    [Fact]
    public void Registry_and_standard_folders_are_fallbacks()
    {
        OnlyOn.Windows();
        Assert.Equal(@"E:\Git\bin\bash.exe", ShellDetector.Detect(new Probe([], @"E:\Git", [@"E:\Git\bin\bash.exe"])).Path);
        Assert.Equal(@"C:\Program Files\Git\bin\bash.exe", ShellDetector.Detect(new Probe([], null, [@"C:\Program Files\Git\bin\bash.exe"])).Path);
    }

    [Fact]
    public void Mingw_git_on_the_path_finds_the_root()
    {
        OnlyOn.Windows();
        var probe = new Probe([@"C:\G\mingw64\bin"], null, [@"C:\G\mingw64\bin\git.exe", @"C:\G\bin\bash.exe"]);
        Assert.Equal(@"C:\G\bin\bash.exe", ShellDetector.Detect(probe).Path);
    }

    [Fact]
    public void This_machine_finds_git_bash_when_git_is_installed()
    {
        if (!OperatingSystem.IsWindows() || Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\GitForWindows", "InstallPath", null) is null)
        {
            Assert.Skip("Git for Windows isn't installed here.");
        }

        var shell = ShellDetector.Detect();
        Assert.Equal(ShellKind.Bash, shell.Kind);
        Assert.EndsWith(@"\bin\bash.exe", shell.Path);
        Assert.DoesNotContain("System32", shell.Path, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Probe(string[] pathDirs, string? registry, string[] files) : ShellDetector.IShellProbe
    {
        public IEnumerable<string> PathDirectories => pathDirs;
        public string? RegistryInstallPath => registry;
        public IEnumerable<string> StandardRoots => [@"C:\Program Files\Git"];

        public bool FileExists(string path) => files.Contains(path, StringComparer.OrdinalIgnoreCase);
    }
}
