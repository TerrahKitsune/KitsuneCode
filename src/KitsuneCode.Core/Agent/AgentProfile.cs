using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// An agent as a session uses it: its config, the system prompt it actually sends (prompt file and context files
/// read from the working folder), and the snapshot that identifies it in the store and the export.
/// </summary>
public sealed class AgentProfile
{
    private AgentProfile(AgentConfig config, string systemPrompt, AgentSnapshot snapshot, KitsuneCode.Core.Skills.SkillCatalog skills)
    {
        Skills = skills;
        Config = config;
        SystemPrompt = systemPrompt;
        Snapshot = snapshot;
    }

    public AgentConfig Config { get; }
    public string SystemPrompt { get; }
    public AgentSnapshot Snapshot { get; }
    public KitsuneCode.Core.Skills.SkillCatalog Skills { get; }
    public string Name => Config.Name;

    public static AgentProfile Load(AgentConfig config, string workingFolder)
    {
        var skills = config.Skills.Count > 0 ? KitsuneCode.Core.Skills.SkillCatalog.Load(config.Skills) : KitsuneCode.Core.Skills.SkillCatalog.Empty;
        string prompt = BuildSystemPrompt(config, workingFolder);
        if (skills.PromptSection() is { } section)
        {
            prompt = prompt.Length == 0 ? section : prompt + "\n\n" + section;
        }

        var json = JsonSerializer.SerializeToNode(config, ConfigLoader.JsonOptions)!.AsObject();
        json["systemPrompt"] = prompt;
        json.Remove("systemPromptFile");
        json.Remove("contextFiles");
        string text = json.ToJsonString(ConfigLoader.JsonOptions);
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
        return new AgentProfile(config, prompt, new AgentSnapshot(hash, config.Name, text), skills);
    }

    private static string BuildSystemPrompt(AgentConfig config, string workingFolder)
    {
        var prompt = new StringBuilder();
        if (config.SystemPromptFile is { } file)
        {
            string path = KitsunePaths.Expand(file);
            if (!File.Exists(path))
            {
                throw new ConfigException(path, null, $"system prompt file of agent '{config.Name}' not found");
            }

            prompt.Append(File.ReadAllText(path).Trim());
        }
        else if (config.SystemPrompt is { } inline)
        {
            prompt.Append(inline.Trim());
        }
        foreach (var contextFile in config.ContextFiles)
        {
            string path = Path.Combine(workingFolder, KitsunePaths.Expand(contextFile));
            if (!File.Exists(path))
            {
                continue;
            }

            if (prompt.Length > 0)
            {
                prompt.Append("\n\n");
            }

            prompt.Append($"# Instructions from {contextFile}\n\n").Append(File.ReadAllText(path).Trim());
        }
        return prompt.ToString();
    }
}
