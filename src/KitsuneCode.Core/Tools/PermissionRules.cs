using System.Text.RegularExpressions;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

/// <summary>How an agent's <c>tools</c> map applies to tool names.</summary>
public static class PermissionRules
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> WildcardCache = new();

    /// <summary>The entry for a tool: <c>off</c> when its server's wildcard is, else its exact name, else the most specific wildcard. Null means not listed.</summary>
    public static Permission? For(IReadOnlyDictionary<string, Permission> tools, string tool) =>
        Source(tools, tool) is { } key ? tools[key] : null;

    /// <summary>The key whose entry <see cref="For"/> gives for a tool: the server's <c>off</c> wildcard, the exact name or the most specific wildcard. Null means not listed.</summary>
    public static string? Source(IReadOnlyDictionary<string, Permission> tools, string tool)
    {
        if (OffServer(tools, tool) is { } server)
        {
            return $"{Mcp.McpServers.ToolPrefix}{server}__*";
        }

        if (tools.ContainsKey(tool))
        {
            return tool;
        }

        return tools.Keys.Where(k => k.Contains('*') && Wildcard(k).IsMatch(tool)).OrderByDescending(k => k.Length).FirstOrDefault();
    }

    /// <summary>The server whose <c>mcp__&lt;server&gt;__*</c> entry is <c>off</c> and covers the tool, or null.</summary>
    public static string? OffServer(IReadOnlyDictionary<string, Permission> tools, string tool) =>
        tools.Where(t => t.Value == Permission.Off && ServerOfWildcard(t.Key) is not null && tool.StartsWith(t.Key[..^1], StringComparison.Ordinal))
            .Select(t => ServerOfWildcard(t.Key)).FirstOrDefault();

    /// <summary>The server a <c>mcp__&lt;server&gt;__*</c> key covers (the only kind of key that may be <c>off</c>); null for any other key.</summary>
    public static string? ServerOfWildcard(string key)
    {
        const string Prefix = Mcp.McpServers.ToolPrefix, End = "__*";
        if (!key.StartsWith(Prefix, StringComparison.Ordinal) || !key.EndsWith(End, StringComparison.Ordinal) || key.Length <= Prefix.Length + End.Length)
        {
            return null;
        }

        string server = key[Prefix.Length..^End.Length];
        return server.Contains('*') ? null : server;
    }

    /// <summary><c>*</c> matches any run of characters; everything else literally.</summary>
    public static Regex Wildcard(string pattern) =>
        WildcardCache.GetOrAdd(pattern, p =>
            new Regex("^" + string.Join(".*", p.Split('*').Select(Regex.Escape)) + "$", RegexOptions.Singleline | RegexOptions.CultureInvariant));
}
