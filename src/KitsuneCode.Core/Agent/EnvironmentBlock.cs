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
    /// <summary>The exit code <see cref="Git"/> reports for a git that was stopped for taking too long.</summary>
    private const int TimedOut = -1;

    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    private static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    public static string Build(string workingFolder, string shellName, ModelConfig model, ProviderType provider, string? loadedModelName, DateTimeOffset now, string? startedBy = null, string? scratchpad = null)
    {
        var lines = new List<string> { $"Date: {now:yyyy-MM-dd}", $"Working folder: {workingFolder}" };
        if (scratchpad is not null)
        {
            lines.Add($"Scratchpad: {scratchpad} (temporary files for this session; not part of the project)");
        }

        lines.Add($"System: {SystemName()}, shell: {shellName}");
        lines.Add($"Model: {ModelLine(model, provider, loadedModelName)}");
        lines.Add($"Git: {GitLine(workingFolder)}");
        if (startedBy is not null)
        {
            lines.Add($"Started by: {startedBy}");
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// The model's name, in order: the configured name, the model the llama.cpp server reports, the vendor's model id
    /// (Anthropic, DeepSeek). Without one the line says the model is unspecified; the config alias is never offered as a name.
    /// </summary>
    public static string ModelLine(ModelConfig model, ProviderType provider, string? loadedModelName)
    {
        string kind = provider switch { ProviderType.Anthropic => "Anthropic", ProviderType.DeepSeek => "DeepSeek", _ => "llama.cpp" };
        bool vendor = provider is ProviderType.Anthropic or ProviderType.DeepSeek;
        string? name = new[] { model.Name, vendor ? model.Id : loadedModelName }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        return name is null ? $"unspecified model, running on {kind}." : $"You are {name}, running on {kind}.";
    }

    /// <summary>The distribution from the text of <c>/etc/os-release</c>: its name and version, e.g. "Ubuntu 24.04"; null when it names neither.</summary>
    public static string? Distribution(string osRelease)
    {
        string? Value(string key) => osRelease.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key + "="))?[(key.Length + 1)..].Trim('"', '\'');
        string? name = Value("NAME"), version = Value("VERSION_ID");
        string text = string.Join(' ', new[] { name, version }.Where(p => !string.IsNullOrWhiteSpace(p)));
        return text.Length == 0 ? null : text;
    }

    public static string GitLine(string folder) => GitLine(folder, GitTimeout);

    internal static string GitLine(string folder, TimeSpan timeout)
    {
        // One process for all of it: this runs on the thread that switches agent or model.
        var status = Git(folder, timeout, "status", "--porcelain=v2", "--branch");
        if (status is null)
        {
            return "git not available";
        }

        if (status.Value.Exit == TimedOut)
        {
            return $"repository (git status took longer than {timeout.TotalSeconds:0.###} s, so the branch and changes are not shown)";
        }

        if (status.Value.Exit != 0)
        {
            return "not a repository (no version control; deleted or overwritten files can't be restored)";
        }

        var lines = status.Value.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string head = lines.FirstOrDefault(l => l.StartsWith("# branch.head "))?["# branch.head ".Length..].Trim() ?? "(detached)";
        string branch = head == "(detached)" ? "(detached HEAD)" : head;
        int changed = lines.Count(l => !l.StartsWith('#'));
        return $"repo, branch {branch}, {(changed == 0 ? "clean" : $"{changed} changed files")}";
    }

    private static string SystemName()
    {
        var version = Environment.OSVersion.Version;
        if (OperatingSystem.IsLinux())
        {
            string? release = File.Exists("/etc/os-release") ? File.ReadAllText("/etc/os-release") : null;
            return $"{(release is null ? null : Distribution(release)) ?? "Linux"} (Linux {version.Major}.{version.Minor}.{version.Build})";
        }
        string name = OperatingSystem.IsWindows() ? (version.Build >= 22000 ? "Windows 11" : "Windows 10") : Environment.OSVersion.Platform.ToString();
        return $"{name} ({version.Major}.{version.Minor}.{version.Build})";
    }

    /// <summary>Runs git; null when git can't be started, <see cref="TimedOut"/> as the exit code when it took too long.</summary>
    private static (int Exit, string Output)? Git(string folder, TimeSpan timeout, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };

        // The repository's config and hooks are files the model can write, and git runs what they name.
        foreach (var option in (string[])["--no-optional-locks", "-c", "core.fsmonitor=false", "-c", $"core.hooksPath={NullDevice}"])
        {
            start.ArgumentList.Add(option);
        }

        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill(true);
                return (TimedOut, string.Empty);
            }
            return output.Wait(TimeSpan.FromSeconds(2)) ? (process.ExitCode, output.Result) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
