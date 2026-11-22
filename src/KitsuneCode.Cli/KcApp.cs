using System.Reflection;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Cli;

/// <summary>The <c>kc</c> entry point: puts the process in its job, makes sure the config folder exists, dispatches.</summary>
static class KcApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        JobObject.EnterSessionJob();
        var paths = KitsunePaths.FromEnvironment();
        try
        {
            FirstRunSetup.Ensure(paths, ShellDetector.Detect);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"kc: could not set up {paths.Root}: {e.Message}");
            return ExitCode.Failure;
        }

        if (args is ["--version"] or ["-v"])
        {
            Console.WriteLine($"kc {Version}");
            return ExitCode.Ok;
        }
        if (args is ["run", ..]) return await Headless.RunCommand.RunAsync(paths, args[1..]);
        Console.Error.WriteLine("kc: unknown command. Try kc --version or kc run.");
        return ExitCode.Usage;
    }

    public static string Version =>
        typeof(KcApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}
