namespace KitsuneCode.Tests;

/// <summary>Marks tests that only make sense on one operating system; elsewhere they are skipped, with the reason.</summary>
internal static class OnlyOn
{
    public static void Linux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Linux-only: it checks Linux process and path behaviour.");
        }
    }

    public static void Windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows-only: it checks Windows paths, Git Bash, PowerShell or job objects.");
        }
    }

    /// <summary>Terminal.Gui needs a real terminal off Windows; a test run with redirected output (CI, a tool) skips the UI tests.</summary>
    public static void Terminal()
    {
        if (!OperatingSystem.IsWindows() && Console.IsOutputRedirected)
        {
            Assert.Skip("Needs an interactive terminal: the full-screen UI can't start with redirected output.");
        }
    }
}
