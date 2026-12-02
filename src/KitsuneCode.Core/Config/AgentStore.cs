using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Config;

/// <summary>
/// Changes to an agent's file: one entry of its <c>tools</c> at a time, with every other key left as it was; and new agents, copied
/// from an existing one. kc writes only a <c>.json</c> file (indented); a <c>.jsonc</c> file, or a <c>.json</c> with comments, is the
/// user's and every change to it is refused (a copy of one is a new <c>.json</c>, without the comments).
/// </summary>
public static class AgentStore
{
    /// <summary>Why kc won't write the file, or null when it will.</summary>
    public static string? Refusal(string agentFile)
    {
        if (agentFile.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
        {
            return ProviderStore.HandManaged(agentFile);
        }

        // kc writes the file again from its JSON, which has no place for comments.
        if (File.Exists(agentFile) && ProviderStore.HasComments(File.ReadAllText(agentFile)))
        {
            return $"{Path.GetFileName(agentFile)} has comments that a change here would lose: edit it by hand, or rename it to .jsonc";
        }

        return null;
    }

    /// <summary>Sets the <c>tools</c> entry <paramref name="key"/> to <paramref name="value"/>, or removes it when the value is null.</summary>
    public static void SetTool(string agentFile, string key, Permission? value)
    {
        if (Refusal(agentFile) is { } refusal)
        {
            throw new AgentStoreException(refusal);
        }

        var root = JsonNode.Parse(File.ReadAllText(agentFile), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }) as JsonObject
            ?? throw new AgentStoreException($"{Path.GetFileName(agentFile)} is not a JSON object.");
        if (root["tools"] is not JsonObject tools)
        {
            if (value is null)
            {
                return;
            }

            root["tools"] = tools = new JsonObject();
        }
        if (value is { } permission)
        {
            tools[key] = JsonSerializer.SerializeToNode(permission, ConfigLoader.JsonOptions);
        }
        else
        {
            tools.Remove(key);
        }

        ProviderStore.Write(agentFile, root);
    }

    /// <summary>Why <paramref name="name"/> can't be the name of a new agent, or null when it can.</summary>
    public static string? NameRefusal(LoadedConfig config, string name)
    {
        if (name.Length == 0)
        {
            return "A new agent needs a name.";
        }

        // This also keeps out anything AgentFile.IsPath would take for a path.
        if (!ProviderStore.IsValidName(name))
        {
            return $"An agent's name is {ProviderStore.NameRule}.";
        }

        if (config.Agents.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } taken)
        {
            return $"There is an agent named '{taken}' already.";
        }

        // The loader refuses two files with one stem, which would stop the whole config loading.
        try
        {
            return KitsunePaths.Existing(config.Paths.AgentsDir, name) is { } file ? $"{Path.GetFileName(file)} exists already in the agents folder." : null;
        }
        catch (ConfigException e)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// Writes <c>agents\&lt;newName&gt;.json</c>: the source agent's file as written, with its <c>name</c> and <c>color</c> replaced (no
    /// <c>color</c> when <paramref name="color"/> is null). A source outside the agents folder has its relative paths made absolute. Returns the
    /// new file's path.
    /// </summary>
    public static string Copy(LoadedConfig config, string sourceName, string newName, string? color)
    {
        var source = config.Agent(sourceName);
        if (source.File is not { } sourceFile)
        {
            throw new AgentStoreException($"The agent {source.Name} has no file to copy.");
        }

        if (NameRefusal(config, newName) is { } refusal)
        {
            throw new AgentStoreException(refusal);
        }

        var root = JsonNode.Parse(File.ReadAllText(sourceFile), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            ?? throw new AgentStoreException($"{Path.GetFileName(sourceFile)} is not a JSON object.");
        root["name"] = newName;
        if (color is null)
        {
            root.Remove("color");
        }
        else
        {
            root["color"] = color;
        }

        if (!ToolPaths.IsInside(sourceFile, config.Paths.AgentsDir))
        {
            AgentFile.Rebase(root, Path.GetDirectoryName(Path.GetFullPath(sourceFile))!);
        }

        Directory.CreateDirectory(config.Paths.AgentsDir);
        string file = Path.Combine(config.Paths.AgentsDir, newName + ".json");
        ProviderStore.Write(file, root);
        return file;
    }

    /// <summary>Whether copying the agent loses comments: its file is <c>.jsonc</c> or a <c>.json</c> with comments.</summary>
    public static bool CopyLosesComments(string agentFile) =>
        agentFile.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase) || (File.Exists(agentFile) && ProviderStore.HasComments(File.ReadAllText(agentFile)));
}
