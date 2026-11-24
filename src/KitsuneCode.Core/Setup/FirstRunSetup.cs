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
        foreach (var dir in new[] { paths.Root, paths.AgentsDir, paths.SkillsDir, paths.LogsDir })
        {
            if (Directory.Exists(dir)) continue;
            Directory.CreateDirectory(dir);
            created.Add(dir);
        }
        // config.jsonc keeps its explanatory header; the files without comments stay .json. An existing file of either name is left alone.
        if (KitsunePaths.Existing(paths.Root, "config") is null) WriteIfMissing(Path.Combine(paths.Root, "config.jsonc"), () => ConfigJson(detectShell()), created);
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

    static void WriteIfMissing(string path, Func<string> content, List<string> created)
    {
        if (File.Exists(path)) return;
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(content());
            created.Add(path);
        }
        catch (IOException) when (File.Exists(path)) { } // another kc created it first
    }

    static string ConfigJson(ShellConfig shell)
    {
        string kind = shell.Kind == ShellKind.Bash ? "bash" : "powershell";
        string shellJson = $"{{ \"kind\": \"{kind}\", \"path\": {JsonSerializer.Serialize(shell.Path)} }}";
        return $$"""
            // KitsuneCode configuration. Secrets are references only: {file:C:/path/key.txt} or {env:NAME}.
            // An Anthropic provider and model look like this:
            //   "anthropic": { "type": "anthropic", "apiKey": "{env:ANTHROPIC_API_KEY}" }
            //   "sonnet": { "provider": "anthropic", "id": "claude-sonnet-5-5", "contextWindow": 200000, "maxOutputTokens": 32000,
            //               "reasoningLevels": ["low", "medium", "high", "xhigh", "max"], "reasoningEffort": "medium" }
            //   (older models such as Haiku 4.5 take level → thinking budget instead: { "low": 2048, "high": 16000 })
            // Optional: "titles": "generated" names sessions with one extra model call after the first answer (the full-screen
            // view only); "titleModel": "<model name>" picks the model for it. The default is the first prompt.
            {
              "providers": {
                "llama": { "type": "openai", "baseUrl": "http://127.0.0.1:9931/v1", "apiKey": "{file:C:/AI/llama/api-key.txt}" }
              },
              "models": {
                "local": {
                  "provider": "llama", "id": "local", "maxOutputTokens": 32768,
                  "preserveReasoning": "currentTurn", "thinkTags": false,
                  "reasoningLevels": ["low", "medium", "high"], "reasoningEffort": "low"
                }
              },
              "defaults": { "agent": "build", "model": "local", "compactAt": 0.85 },
              "shell": {{shellJson}},
              "retries": 3
            }

            """;
    }
}
