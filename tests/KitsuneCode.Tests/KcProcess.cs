using System.Diagnostics;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests;

/// <summary>Runs the real <c>kc</c> in a process of its own, with a profile folder (and optionally a KITSUNECODE_HOME) so the user's own settings are never touched.</summary>
static class KcProcess
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Like <see cref="RunAsync"/>, with what kc wrote to stderr as well.</summary>
    public static async Task<(int Exit, string Output, string Error)> RunWithErrorsAsync(string profile, string? home, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = profile,
        };
        Isolate(start, profile, home);
        using var kc = Process.Start(start)!;
        kc.StandardInput.Close();
        var error = kc.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        string output = await kc.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await kc.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);
        return (kc.ExitCode, output, await error);
    }

    /// <summary>Points a launched kc at a profile folder of its own; without an explicit home the variable that would send it to the real config is cleared.</summary>
    public static void Isolate(ProcessStartInfo start, string profile, string? home = null)
    {
        start.Environment["USERPROFILE"] = profile;
        start.Environment["HOME"] = profile;
        if (home is null) start.Environment.Remove(KitsunePaths.HomeVariable);
        else start.Environment[KitsunePaths.HomeVariable] = home;
    }

    public static async Task<(int Exit, string Output)> RunAsync(string profile, string? home, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), .. args])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = profile,
        };
        Isolate(start, profile, home);
        using var kc = Process.Start(start)!;
        kc.StandardInput.Close();
        string output = await kc.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await kc.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);
        return (kc.ExitCode, output);
    }
}
