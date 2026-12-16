using System.Collections.Concurrent;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;

namespace KitsuneCode.Core.Mcp;

/// <summary>
/// The sign-ins of the MCP servers that asked for one, one file per server in <c>oauth\</c>, readable by the current user only and
/// replaced in one step, so sessions sharing the folder each see a whole file. Without a folder they are kept in memory, for this
/// session only.
/// </summary>
internal sealed class McpOAuthStore(string? folder, FileLog log)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConcurrentDictionary<string, McpOAuthFile> _inMemory = new();

    /// <summary>Where a server's sign-in is kept: <c>&lt;alias&gt;.json</c> in the folder.</summary>
    public static string FileOf(string folder, string server) => Path.Combine(folder, McpToolDefinitions.Sanitized(server) + ".json");

    /// <summary>
    /// The server's sign-in; null when there is none, it can't be read, or it was made for another URL (the server's URL has changed,
    /// so its tokens are not sent to it). A null <paramref name="url"/> takes it whatever its URL.
    /// </summary>
    public McpOAuthFile? Read(string server, string? url)
    {
        var saved = folder is null ? _inMemory.GetValueOrDefault(server) : ReadFile(server);
        return saved is not null && (url is null || saved.Url == url) ? saved : null;
    }

    public void Write(string server, McpOAuthFile saved)
    {
        if (folder is null)
        {
            _inMemory[server] = saved;
            return;
        }

        Directory.CreateDirectory(folder);
        string text = JsonSerializer.Serialize(saved, Json);

        // Two sessions replacing the file at once: the second move waits for the first.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                AtomicFile.WriteOwnerOnly(FileOf(folder, server), text);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(20);
            }
        }
    }

    public void Delete(string server)
    {
        if (folder is null)
        {
            _inMemory.TryRemove(server, out _);
            return;
        }

        File.Delete(FileOf(folder, server));
    }

    private McpOAuthFile? ReadFile(string server)
    {
        string path = FileOf(folder!, server);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            // Another session may replace the file while it is read; sharing delete lets its move go through.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<McpOAuthFile>(stream, Json);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Write($"mcp {server}: its sign-in could not be read", e);
            return null;
        }
    }
}
