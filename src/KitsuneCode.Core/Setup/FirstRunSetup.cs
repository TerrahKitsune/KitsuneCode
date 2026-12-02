using System.Text.Json;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Setup;

/// <summary>Creates the config folder and whatever of its files is missing. Never overwrites a file.</summary>
public static class FirstRunSetup
{
    /// <summary>Returns the paths it created.</summary>
    public static IReadOnlyList<string> Ensure(KitsunePaths paths, Func<ShellConfig> detectShell)
    {
        var created = new List<string>();
        foreach (var dir in new[] { paths.Root, paths.AgentsDir, paths.ProvidersDir, paths.SkillsDir, paths.LogsDir })
        {
            if (Directory.Exists(dir))
            {
                continue;
            }

            Directory.CreateDirectory(dir);
            created.Add(dir);
        }

        // kc writes only .json files (a .jsonc is the user's, read only). An existing config of either name is left alone.
        if (KitsunePaths.Existing(paths.Root, "config") is null)
        {
            WriteIfMissing(Path.Combine(paths.Root, "config.json"), () => ConfigJson(detectShell()), created);
        }

        WriteIfMissing(paths.McpFile, () => "{\n  \"servers\": {}\n}\n", created);

        // Only seed the example agents into an empty agents folder, so deleting one by hand sticks.
        if (!Directory.EnumerateFiles(paths.AgentsDir).Any(KitsunePaths.IsConfigFile))
        {
            WriteIfMissing(Path.Combine(paths.AgentsDir, "build.json"), () => DefaultAgents.BuildJson(paths.IsDefault ? null : paths.SkillsDir), created);
            WriteIfMissing(Path.Combine(paths.AgentsDir, "plan.json"), () => DefaultAgents.PlanJson(), created);
            WriteIfMissing(Path.Combine(paths.AgentsDir, "coordinator.json"), () => DefaultAgents.CoordinatorJson(), created);
        }
        return created;
    }

    private static void WriteIfMissing(string path, Func<string> content, List<string> created)
    {
        if (File.Exists(path))
        {
            return;
        }

        // The content is built before the file exists: a failure in building it leaves no empty file behind.
        string text = content();
        try
        {
            AtomicFile.CreateNew(path, text);
            created.Add(path);
        }
        catch (IOException) when (File.Exists(path)) { } // another kc created it first
    }

    /// <summary>No header and no providers: kc owns this file (it sets the default model), and providers and models live in <c>providers\</c>.</summary>
    private static string ConfigJson(ShellConfig shell)
    {
        string kind = shell.Kind == ShellKind.Bash ? "bash" : "powershell";
        string shellJson = $"{{ \"kind\": \"{kind}\", \"path\": {JsonSerializer.Serialize(shell.Path)} }}";
        return $$"""
            {
              "defaults": { "agent": "build", "compactAt": 0.85 },
              "shell": {{shellJson}},
              "retries": 3
            }

            """;
    }
}
