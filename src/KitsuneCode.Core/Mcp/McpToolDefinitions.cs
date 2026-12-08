using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Mcp;

/// <summary>The tools of MCP servers as the model sees them: the names they get, and a hash that tells whether their definitions changed.</summary>
internal static partial class McpToolDefinitions
{
    private const int MaxNameLength = 64;

    /// <summary>A hash of the tools in canonical form: sorted by name, with every object's keys sorted. Array order is meaning, so it stays.</summary>
    public static string Hash(IEnumerable<McpReportedTool> tools)
    {
        var canonical = new JsonArray();
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            canonical.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = Canonical(JsonSerializer.SerializeToNode(tool.InputSchema)),
            });
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToJsonString())));
    }

    /// <summary><paramref name="text"/> with what a model API does not take in a tool name replaced by <c>_</c>.</summary>
    public static string Sanitized(string text) => UnsafeNameCharacters().Replace(text, "_");

    /// <summary>
    /// A tool's name without the server's own name at its start (<c>mint_bash</c> on server <c>mint</c> is <c>bash</c>), so a server that already
    /// prefixes its tools does not get the prefix twice. A tool that is nothing but the prefix keeps its name.
    /// </summary>
    public static string WithoutServerPrefix(string serverAlias, string toolName)
    {
        if (!toolName.StartsWith(serverAlias + "_", StringComparison.OrdinalIgnoreCase))
        {
            return toolName;
        }

        string rest = toolName[serverAlias.Length..].TrimStart('_');
        return rest.Length == 0 ? toolName : rest;
    }

    /// <summary>Whether a <c>tools</c> key naming an MCP tool uses only characters a tool name can hold (wildcards allowed); the names the model sees are sanitised, so a key with other characters never matches.</summary>
    public static bool IsMatchableKey(string key) => !UnsafeKeyCharacters().IsMatch(key);

    /// <summary>
    /// <paramref name="name"/> as it goes to the model API, which takes up to 64 characters, and so that no two tools end up with one name:
    /// a name that is <paramref name="taken"/> gets a number at its end.
    /// </summary>
    public static string UniqueName(string name, Func<string, bool> taken)
    {
        if (name.Length > MaxNameLength)
        {
            name = name[..MaxNameLength];
        }

        string candidate = name;
        for (int n = 2; taken(candidate); n++)
        {
            string suffix = $"_{n}";
            candidate = name[..Math.Min(name.Length, MaxNameLength - suffix.Length)] + suffix;
        }

        return candidate;
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Canonical)]),
        _ => node?.DeepClone(),
    };

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex UnsafeNameCharacters();

    [GeneratedRegex("[^A-Za-z0-9_*?-]")]
    private static partial Regex UnsafeKeyCharacters();
}
