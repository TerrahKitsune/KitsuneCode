using System.Diagnostics;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The short block that ends the system prompt: date, working folder, system and shell, model and the git state.
/// Read when a session starts or resumes, when the agent or model changes and when compaction rebuilds the context,
/// not on every call.
/// </summary>
public static class EnvironmentBlock
{
    public static string Build(string workingFolder, string shellName, ModelConfig model, ProviderType provider, DateTimeOffset now) => $"""
        Date: {now:yyyy-MM-dd}
        Working folder: {workingFolder}
        System: {SystemName()}, shell: {shellName}
        Model: {ModelLine(model, provider)}
        Git: {GitLine(workingFolder)}
        """;

    public static string ModelLine(ModelConfig model, ProviderType provider) =>
        $"You are {(string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name)}, running on {(provider == ProviderType.Anthropic ? "Anthropic" : "llama.cpp")}.";

    static string SystemName()
    {
        var version = Environment.OSVersion.Version;
        string name = OperatingSystem.IsWindows() ? (version.Build >= 22000 ? "Windows 11" : "Windows 10") : Environment.OSVersion.Platform.ToString();
        return $"{name} ({version.Major}.{version.Minor}.{version.Build})";
    }

    public static string GitLine(string folder)
    {
        var inside = Git(folder, "rev-parse", "--is-inside-work-tree");
        if (inside is null) return "git not available";
        if (inside.Value.Exit != 0 || inside.Value.Output.Trim() != "true")
            return "not a repository (no version control; deleted or overwritten files can't be restored)";
        string branch = Git(folder, "branch", "--show-current")?.Output.Trim() is { Length: > 0 } b ? b : "(detached HEAD)";
        int changed = Git(folder, "status", "--porcelain")?.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length ?? 0;
        return $"repo, branch {branch}, {(changed == 0 ? "clean" : $"{changed} changed files")}";
    }

    /// <summary>Runs git; null when git can't be started.</summary>
    static (int Exit, string Output)? Git(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--no-optional-locks");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                process.Kill(true);
                return null;
            }
            return (process.ExitCode, output.Result);
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
