using System.Reflection;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Cli;

/// <summary>The <c>kc</c> entry point: puts the process in its job, makes sure the config folder exists, dispatches.</summary>
internal static class KcApp
{
    public static string Version =>
        typeof(KcApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static async Task<int> RunAsync(string[] args)
    {
        if (!OpensFullScreen(args))
        {
            WriteUtf8();
        }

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
        if (args is ["--help"] or ["-h"] or ["help"])
        {
            Console.WriteLine(Help.Text);
            return ExitCode.Ok;
        }
        if (Help.RequestedTopic(args) is { } command)
        {
            string? topic = Help.For(command);
            if (topic is null)
            {
                Console.Error.WriteLine($"kc: no help for '{command}'. See kc --help.");
            }
            else
            {
                Console.WriteLine(topic);
            }

            return topic is null ? ExitCode.Usage : ExitCode.Ok;
        }
        try
        {
            return await DispatchAsync(paths, args);
        }
        catch (SessionDatabaseException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Failure;
        }
    }

    private static async Task<int> DispatchAsync(KitsunePaths paths, string[] args)
    {
        if (OpensFullScreen(args))
        {
            return Ui.FullScreen.Run(paths, args);
        }

        if (args is ["run", ..])
        {
            return await Headless.RunCommand.RunAsync(paths, args[1..]);
        }

        if (Commands.ControlCommands.Handles(args))
        {
            return await Commands.ControlCommands.RunAsync(paths, args);
        }

        if (args is ["providers" or "models", ..])
        {
            return Commands.ProviderCommands.Run(paths, args);
        }

        if (args is ["sessions" or "projects" or "export" or "compact", ..])
        {
            return await Commands.SessionCommands.RunAsync(paths, args);
        }

        Console.Error.WriteLine("kc: unknown command. See kc --help.");
        return ExitCode.Usage;
    }

    /// <summary>No arguments, or options only (other than <c>--version</c> and <c>--help</c>), open the full-screen UI.</summary>
    private static bool OpensFullScreen(string[] args) =>
        (args.Length == 0 || args[0].StartsWith("--")) && args is not (["--version"] or ["--help"]);

    /// <summary>
    /// Every command but the full-screen UI writes UTF-8 whatever the console's code page is, so the · between agent and model
    /// arrives as one character.
    /// </summary>
    private static void WriteUtf8()
    {
        var utf8 = new System.Text.UTF8Encoding(false);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    }
}
