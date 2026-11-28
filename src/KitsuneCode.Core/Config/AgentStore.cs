using System.Text.Json;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Config;

/// <summary>A change to an agent's file that can't be made; the message goes to the user as it is.</summary>
public sealed class AgentStoreException(string message) : Exception(message);

/// <summary>
/// Changes to an agent's file: one entry of its <c>tools</c> at a time, with every other key left as it was. kc writes only a
/// <c>.json</c> file (indented); a <c>.jsonc</c> file, or a <c>.json</c> with comments, is the user's and every change to it is refused.
/// </summary>
public static class AgentStore
{
    /// <summary>Why kc won't write the file, or null when it will.</summary>
    public static string? Refusal(string agentFile)
    {
        if (agentFile.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase)) return ProviderStore.HandManaged(agentFile);
        // kc writes the file again from its JSON, which has no place for comments.
        if (File.Exists(agentFile) && ProviderStore.HasComments(File.ReadAllText(agentFile)))
            return $"{Path.GetFileName(agentFile)} has comments that a change here would lose: edit it by hand, or rename it to .jsonc";
        return null;
    }

    /// <summary>Sets the <c>tools</c> entry <paramref name="key"/> to <paramref name="value"/>, or removes it when the value is null.</summary>
    public static void SetTool(string agentFile, string key, Permission? value)
    {
        if (Refusal(agentFile) is { } refusal) throw new AgentStoreException(refusal);
        var root = JsonNode.Parse(File.ReadAllText(agentFile), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }) as JsonObject
            ?? throw new AgentStoreException($"{Path.GetFileName(agentFile)} is not a JSON object.");
        if (root["tools"] is not JsonObject tools)
        {
            if (value is null) return;
            root["tools"] = tools = new JsonObject();
        }
        if (value is { } permission) tools[key] = JsonSerializer.SerializeToNode(permission, ConfigLoader.JsonOptions);
        else tools.Remove(key);
        ProviderStore.Write(agentFile, root);
    }
}
