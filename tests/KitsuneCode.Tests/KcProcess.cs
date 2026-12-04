using System.Diagnostics;
using System.Text;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests;

/// <summary>Runs the real <c>kc</c> in a process of its own, with a profile folder (and optionally a KITSUNECODE_HOME) so the user's own settings are never touched.</summary>
internal static class KcProcess
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Points a launched kc at a profile folder of its own; without an explicit home the variable that would send it to the real config is cleared.</summary>
    public static void Isolate(ProcessStartInfo start, string profile, string? home = null)
    {
        start.Environment["USERPROFILE"] = profile;
        start.Environment["HOME"] = profile;
        if (home is null)
        {
            start.Environment.Remove(KitsunePaths.HomeVariable);
        }
        else
        {
            start.Environment[KitsunePaths.HomeVariable] = home;
        }
    }

    /// <summary>
    /// Talks to a launched kc in UTF-8, as kc reads and writes its standard streams. Left unset, they are read and written in the
    /// code page of the test host's console, which differs between a terminal and Visual Studio. Only redirected streams take an
    /// encoding.
    /// </summary>
    public static void Utf8(ProcessStartInfo start)
    {
        var utf8 = new UTF8Encoding(false);
        if (start.RedirectStandardInput)
        {
            start.StandardInputEncoding = utf8;
        }

        if (start.RedirectStandardOutput)
        {
            start.StandardOutputEncoding = utf8;
        }

        if (start.RedirectStandardError)
        {
            start.StandardErrorEncoding = utf8;
        }
    }

    /// <summary>Runs kc with <paramref name="stdin"/> as its input (nothing when null), and returns its exit code and what it wrote to stdout and stderr. A kc still running when the wait ends is killed.</summary>
    public static async Task<(int Exit, string Output, string Error)> RunWithInputAsync(string profile, string? home, string? stdin, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = profile,
        };
        Utf8(start);
        Isolate(start, profile, home);
        using var kc = Process.Start(start)!;
        try
        {
            if (stdin is not null)
            {
                await kc.StandardInput.WriteAsync(stdin);
            }

            kc.StandardInput.Close();
            var error = kc.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            string output = await kc.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);
            await kc.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);
            return (kc.ExitCode, output, await error);
        }
        finally
        {
            if (!kc.HasExited)
            {
                kc.Kill(entireProcessTree: true);
            }
        }
    }

    public static Task<(int Exit, string Output, string Error)> RunWithErrorsAsync(string profile, string? home, params string[] args) =>
        RunWithInputAsync(profile, home, null, args);

    public static async Task<(int Exit, string Output)> RunAsync(string profile, string? home, params string[] args)
    {
        var (exit, output, _) = await RunWithInputAsync(profile, home, null, args);
        return (exit, output);
    }
}
