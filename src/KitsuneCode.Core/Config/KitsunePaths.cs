namespace KitsuneCode.Core.Config;

/// <summary>Where KitsuneCode keeps its configuration and data: <c>%USERPROFILE%\.config\kitsunecode\</c>, or the folder <c>KITSUNECODE_HOME</c> names.</summary>
public sealed class KitsunePaths(string root)
{
    public const string HomeVariable = "KITSUNECODE_HOME";

    /// <summary>The user's home: <c>USERPROFILE</c> when set (Windows, and an isolated profile in tests), else the system's (<c>HOME</c> on Linux).</summary>
    public static string UserProfile =>
        Environment.GetEnvironmentVariable("USERPROFILE") is { Length: > 0 } profile ? profile : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>The config file as it exists (<c>config.jsonc</c> or <c>config.json</c>), else where first-run setup writes it. Both existing is a config error.</summary>
    public string ConfigFile => Existing(Root, "config") ?? Path.Combine(Root, "config.json");
    public string McpFile => Existing(Root, "mcp") ?? Path.Combine(Root, "mcp.json");
    public string AgentsDir => Path.Combine(Root, "agents");
    public string ProvidersDir => Path.Combine(Root, "providers");
    public string SkillsDir => Path.Combine(Root, "skills");
    public string LogsDir => Path.Combine(Root, "logs");

    /// <summary>The last tool list each MCP server reported, <c>&lt;alias&gt;.json</c>, so its tools stay offered while it is down.</summary>
    public string McpCacheDir => Path.Combine(Root, "cache", "mcp");

    /// <summary>The sign-in of each MCP server that asked for one, <c>&lt;alias&gt;.json</c>: its tokens, readable by the current user only.</summary>
    public string OAuthDir => Path.Combine(Root, "oauth");

    public string Database => Path.Combine(Root, "sessions.db");

    /// <summary>Whether this is the default folder, not one chosen with <c>KITSUNECODE_HOME</c>.</summary>
    public bool IsDefault => Root == ForUserProfile(UserProfile).Root;

    /// <summary>The file <c>stem.json</c> or <c>stem.jsonc</c> in <paramref name="folder"/>, or null when neither exists. Both is a config error naming both.</summary>
    public static string? Existing(string folder, string stem)
    {
        var found = new[] { ".json", ".jsonc" }.Select(e => Path.Combine(folder, stem + e)).Where(File.Exists).ToList();
        if (found.Count > 1)
        {
            throw new ConfigException(found[0], null, $"{Path.GetFileName(found[1])} exists too; keep only one of the two");
        }

        return found.FirstOrDefault();
    }

    /// <summary>Whether a path is a config file: <c>.json</c> (strict) or <c>.jsonc</c> (comments allowed).</summary>
    public static bool IsConfigFile(string path) =>
        Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".jsonc", StringComparison.OrdinalIgnoreCase);

    public static KitsunePaths ForUserProfile(string userProfile) =>
        new(Path.Combine(userProfile, ".config", "kitsunecode"));

    /// <summary><c>KITSUNECODE_HOME</c> when it is set and not empty (the whole config folder), else <c>~\.config\kitsunecode</c>.</summary>
    public static KitsunePaths FromEnvironment() =>
        Environment.GetEnvironmentVariable(HomeVariable) is { Length: > 0 } home ? new(home) : ForUserProfile(UserProfile);

    /// <summary>
    /// Expands a configured path: <c>%USERPROFILE%</c> (the home folder on Linux too), other environment variables, and a
    /// leading <c>~</c> as the home folder.
    /// </summary>
    public static string Expand(string path)
    {
        string expanded = Environment.ExpandEnvironmentVariables(path.Replace("%USERPROFILE%", UserProfile, StringComparison.OrdinalIgnoreCase));
        bool atHome = expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal);
        return atHome ? UserProfile + expanded[1..] : expanded;
    }

    public string SessionLogDir(string sessionId) => Path.Combine(LogsDir, sessionId);

    /// <summary>The session's scratchpad: a folder for throwaway files, inside the session's log folder, so deleting the session deletes it.</summary>
    public string SessionScratchDir(string sessionId) => Path.Combine(SessionLogDir(sessionId), "scratch");

    /// <summary>Removes a session's log folder: its log, the full tool outputs and the images. Best effort, so a folder that can't be removed (a file in use) is not an error here: false says it is still there. The session's lock must have been released.</summary>
    public bool DeleteSessionLogs(string sessionId)
    {
        try
        {
            Directory.Delete(SessionLogDir(sessionId), recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return true;
    }
}
