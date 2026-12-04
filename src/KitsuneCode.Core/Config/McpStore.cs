using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Core.Config;

/// <summary>
/// Changes to <c>mcp.json</c>: add and remove servers, enable and disable their tools. kc writes only a <c>.json</c> file (indented);
/// a <c>.jsonc</c> file, or a <c>.json</c> with comments, is the user's and every change to it is refused, never partly made.
/// </summary>
/// <param name="paths">Where kc's config and cache files are.</param>
/// <param name="log">Where a cache file that could not be deleted is noted; a remove does not fail for it.</param>
public sealed class McpStore(KitsunePaths paths, FileLog? log = null)
{
    private McpConfig Current => ConfigLoader.Load(paths).Mcp;

    public void AddServer(string name, McpServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new McpStoreException("A server needs a name.");
        }

        name = name.Trim();
        var current = Current;
        if (current.Servers.ContainsKey(name))
        {
            throw new McpStoreException($"A server named '{name}' exists already.");
        }

        // The alias names the server's tools and its cache file, so two servers may not share one, not even in another case: Windows file names ignore it.
        if (current.Servers.Keys.FirstOrDefault(n => McpToolDefinitions.Sanitized(n).Equals(McpToolDefinitions.Sanitized(name), StringComparison.OrdinalIgnoreCase)) is { } clash)
        {
            throw new McpStoreException($"'{name}' is too close to '{clash}': their tool names (mcp__{McpToolDefinitions.Sanitized(name)}__…) differ at most in case; pick another name.");
        }

        if (ConfigLoader.ServerProblem(server) is (var field, var problem))
        {
            throw new McpStoreException($"{field} {problem}.");
        }

        string file = ManagedFile();
        var root = File.Exists(file) ? Read(file) : new JsonObject();
        if (root["servers"] is not JsonObject servers)
        {
            root["servers"] = servers = new JsonObject();
        }

        servers[name] = Entry(server);
        ProviderStore.Write(file, root);
    }

    public void RemoveServer(string name)
    {
        if (!Current.Servers.ContainsKey(name))
        {
            throw new McpStoreException($"No MCP server named '{name}'.");
        }

        string file = ManagedFile();
        var root = Read(file);
        ((JsonObject)root["servers"]!).Remove(name);
        ProviderStore.Write(file, root);

        // The server is gone from mcp.json either way; a cache file left behind is only a stale list.
        try
        {
            if (File.Exists(CacheFile(paths, name)))
            {
                File.Delete(CacheFile(paths, name));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Write($"mcp {name}: removed, but its tool cache could not be deleted: {e.Message}");
        }
    }

    /// <summary>Disables or enables one tool of a server.</summary>
    /// <param name="server">The server's name in <c>mcp.json</c>.</param>
    /// <param name="tool">The tool's name as the server reports it, not its <c>mcp__</c> name.</param>
    /// <param name="disabled">True disables the tool, false enables it again.</param>
    public void SetToolDisabled(string server, string tool, bool disabled)
    {
        if (!Current.Servers.TryGetValue(server, out var config))
        {
            throw new McpStoreException($"No MCP server named '{server}'.");
        }

        if (config.DisabledTools.Contains(tool) == disabled)
        {
            return;
        }

        string file = ManagedFile();
        var root = Read(file);
        var entry = (JsonObject)root["servers"]![server]!;
        var names = disabled ? [.. config.DisabledTools, tool] : config.DisabledTools.Where(t => t != tool).ToList();
        if (names.Count > 0)
        {
            entry["disabledTools"] = new JsonArray([.. names.Select(n => (JsonNode)JsonValue.Create(n)!)]);
        }
        else
        {
            entry.Remove("disabledTools");
        }

        ProviderStore.Write(file, root);
    }

    /// <summary>Where a server's last reported tool list is kept: <c>cache\mcp\&lt;alias&gt;.json</c>.</summary>
    private static string CacheFile(KitsunePaths paths, string server) => McpToolCache.FileOf(paths.McpCacheDir, server);

    private static JsonObject Read(string file) =>
        JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }) as JsonObject
        ?? throw new McpStoreException($"{Path.GetFileName(file)} is not a JSON object.");

    /// <summary>A new server as it is written: what the menu asks for, with the rest left to the defaults.</summary>
    private static JsonObject Entry(McpServerConfig server)
    {
        var entry = new JsonObject { ["type"] = server.Type == McpTransport.Http ? "http" : "stdio" };
        if (server.Command is { Length: > 0 } command)
        {
            entry["command"] = command;
        }

        if (server.Args.Count > 0)
        {
            entry["args"] = new JsonArray([.. server.Args.Select(a => (JsonNode)JsonValue.Create(a)!)]);
        }

        if (server.Url is { Length: > 0 } url)
        {
            entry["url"] = url;
        }

        return entry;
    }

    private string ManagedFile()
    {
        string file = paths.McpFile;
        if (file.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase))
        {
            throw new McpStoreException(ProviderStore.HandManaged(file));
        }

        // kc writes the file again from its JSON, which has no place for comments.
        if (File.Exists(file) && ProviderStore.HasComments(File.ReadAllText(file)))
        {
            throw new McpStoreException($"{Path.GetFileName(file)} has comments that a change here would lose: edit it by hand, or rename it to .jsonc");
        }

        return file;
    }
}
