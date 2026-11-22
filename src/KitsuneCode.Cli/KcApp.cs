using System.Reflection;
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
            return ExitCodes.Infrastructure;
        }

        if (args is ["--version"] or ["-v"])
        {
            Console.WriteLine($"kc {Version}");
            return ExitCodes.Ok;
        }
        await Task.CompletedTask;
        Console.Error.WriteLine("kc: unknown command. Try kc --version.");
        return ExitCodes.Usage;
    }

    public static string Version =>
        typeof(KcApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}

static class ExitCodes
{
    public const int Ok = 0;
    public const int Infrastructure = 1;
    public const int Usage = 2;
    public const int Limit = 3;
    public const int Cancelled = 130;
}
