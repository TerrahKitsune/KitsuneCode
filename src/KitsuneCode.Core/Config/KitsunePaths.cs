namespace KitsuneCode.Core.Config;

/// <summary>Where KitsuneCode keeps its configuration and data: <c>%USERPROFILE%\.config\kitsunecode\</c>.</summary>
public sealed class KitsunePaths(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string ConfigFile => Path.Combine(Root, "config.json");
    public string McpFile => Path.Combine(Root, "mcp.json");
    public string AgentsDir => Path.Combine(Root, "agents");
    public string SkillsDir => Path.Combine(Root, "skills");
    public string LogsDir => Path.Combine(Root, "logs");
    public string Database => Path.Combine(Root, "sessions.db");

    public string SessionLogDir(string sessionId) => Path.Combine(LogsDir, sessionId);

    public static KitsunePaths ForUserProfile(string userProfile) =>
        new(Path.Combine(userProfile, ".config", "kitsunecode"));

    /// <summary>The user's home: <c>USERPROFILE</c> when set (Windows, and an isolated profile in tests), else the system's (<c>HOME</c> on Linux).</summary>
    public static string UserProfile =>
        Environment.GetEnvironmentVariable("USERPROFILE") is { Length: > 0 } profile ? profile : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static KitsunePaths FromEnvironment() => ForUserProfile(UserProfile);

    /// <summary>Expands <c>%USERPROFILE%</c> (the home folder on Linux too) and other environment variables in a configured path.</summary>
    public static string Expand(string path) =>
        Environment.ExpandEnvironmentVariables(path.Replace("%USERPROFILE%", UserProfile, StringComparison.OrdinalIgnoreCase));
}
