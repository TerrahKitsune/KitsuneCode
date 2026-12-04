using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// The tools each server reported last, kept in the cache folder (<c>cache\mcp</c>), so they are offered before the server is up.
/// Without a folder nothing is kept.
/// </summary>
internal sealed class McpToolCache(string? folder, FileLog log)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Where a server's last reported tools are kept: <c>&lt;alias&gt;.json</c> in the cache folder.</summary>
    public static string FileOf(string folder, string server) => Path.Combine(folder, McpToolDefinitions.Sanitized(server) + ".json");

    /// <summary>The tools a server reported last; null when there are none or they can't be read (the next connect replaces them).</summary>
    public IReadOnlyList<McpReportedTool>? Read(string server)
    {
        if (folder is null || !File.Exists(FileOf(folder, server)))
        {
            return null;
        }

        try
        {
            var reported = JsonSerializer.Deserialize<List<McpReportedTool>>(File.ReadAllText(FileOf(folder, server)), Json);
            return reported is { Count: > 0 } ? reported : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            log.Write($"mcp {server}: the tool cache could not be read", e);
            return null;
        }
    }

    public void Write(string server, IReadOnlyList<McpReportedTool> reported)
    {
        if (folder is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            AtomicFile.WriteAllText(FileOf(folder, server), JsonSerializer.Serialize(reported, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Write($"mcp {server}: the tool cache could not be written", e);
        }
    }
}
