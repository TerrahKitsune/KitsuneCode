using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

/// <summary>
/// An agent defined in a file of its own (<c>kc --agent path\to\agent.json</c>): the format of <c>agents\*.json</c>, with
/// relative paths inside it resolved against the file's folder, so the file works wherever it lives.
/// </summary>
public static partial class AgentFile
{
    /// <summary>Whether <c>--agent</c>'s value is a file (it has a path separator or ends in <c>.json</c> or <c>.jsonc</c>) rather than an agent name.</summary>
    public static bool IsPath(string value) =>
        value.Contains('/') || value.Contains('\\') || KitsunePaths.IsConfigFile(value);

    /// <summary>
    /// Reads the file and returns the config with that agent added, replacing a same-named one from the agents folder
    /// for this process only. <paramref name="name"/> is the agent's name.
    /// </summary>
    public static LoadedConfig Add(LoadedConfig config, string file, out string name)
    {
        string path = Path.GetFullPath(KitsunePaths.Expand(file));
        if (!File.Exists(path))
        {
            throw new ConfigException(path, null, "agent file not found");
        }

        var agent = ConfigLoader.ReadAgent(path);
        Rebase(agent, Path.GetDirectoryName(path)!);
        ConfigLoader.KeepSecretsOutOfProcesses(agent, config.App, config.Mcp);
        var agents = new Dictionary<string, AgentConfig>(config.Agents, StringComparer.OrdinalIgnoreCase) { [agent.Name] = agent };
        name = agent.Name;
        return new LoadedConfig(config.Paths, config.App, config.Mcp, agents);
    }

    /// <summary>
    /// The same as <see cref="Rebase(AgentConfig, string)"/>, on the file's JSON: a copy of an agent file written to another folder then
    /// finds what the original found. Every other key is left as it was.
    /// </summary>
    internal static void Rebase(JsonObject agent, string folder)
    {
        RebaseString(agent, "systemPromptFile", path => Rooted(path, folder)!);
        if (agent["compaction"] is JsonObject compaction)
        {
            RebaseString(compaction, "promptFile", path => Rooted(path, folder)!);
        }

        if (agent["skills"] is JsonArray skills)
        {
            for (int i = 0; i < skills.Count; i++)
            {
                if (skills[i] is JsonObject source)
                {
                    RebaseString(source, "folder", path => Rooted(path, folder)!);
                }
                else if (skills[i]?.GetValueKind() == JsonValueKind.String)
                {
                    skills[i] = Rooted(skills[i]!.GetValue<string>(), folder);
                }
            }
        }

        if (agent["hooks"] is JsonObject hooks)
        {
            foreach (var (_, list) in hooks)
                foreach (var hook in (list as JsonArray ?? []).OfType<JsonObject>())
                {
                    RebaseString(hook, "command", command => RebaseCommand(command, folder));
                }
        }
    }

    /// <summary>A word of the command (the program or an argument) that is a relative path to an existing file in the folder becomes absolute; nothing else is touched.</summary>
    internal static string RebaseCommand(string command, string folder) =>
        CommandWord().Replace(command, match =>
        {
            string word = match.Value;
            bool quoted = word.StartsWith('"') && word.EndsWith('"') && word.Length >= 2;
            string inner = quoted ? word[1..^1] : word;
            if (inner.Length == 0 || Path.IsPathRooted(KitsunePaths.Expand(inner)))
            {
                return word;
            }

            string full = Path.GetFullPath(Path.Combine(folder, inner));
            if (!File.Exists(full))
            {
                return word;
            }

            // Keep the separators the file's author used: a shell such as bash takes backslashes as escapes.
            if (!inner.Contains('\\'))
            {
                full = full.Replace('\\', '/');
            }

            return quoted || full.Contains(' ') ? $"\"{full}\"" : full;
        });

    /// <summary>Makes the agent's relative file paths absolute: prompt files, skills folders, and script paths in hook commands that name an existing file.</summary>
    /// <remarks>The JSON overload below follows the same keys; a path added here is added there.</remarks>
    private static void Rebase(AgentConfig agent, string folder)
    {
        agent.SystemPromptFile = Rooted(agent.SystemPromptFile, folder);
        agent.Compaction.PromptFile = Rooted(agent.Compaction.PromptFile, folder);
        foreach (var skills in agent.Skills)
        {
            skills.Folder = Rooted(skills.Folder, folder)!;
        }

        foreach (var hooks in agent.Hooks.Values)
        {
            foreach (var hook in hooks)
            {
                hook.Command = RebaseCommand(hook.Command, folder);
            }
        }
    }

    private static void RebaseString(JsonObject parent, string key, Func<string, string> rebase)
    {
        if (parent[key]?.GetValueKind() == JsonValueKind.String)
        {
            parent[key] = rebase(parent[key]!.GetValue<string>());
        }
    }

    private static string? Rooted(string? path, string folder)
    {
        if (path is null)
        {
            return null;
        }

        string expanded = KitsunePaths.Expand(path);
        return Path.IsPathRooted(expanded) ? path : Path.GetFullPath(Path.Combine(folder, expanded));
    }

    [GeneratedRegex("\"[^\"]*\"|\\S+")]
    private static partial Regex CommandWord();
}
