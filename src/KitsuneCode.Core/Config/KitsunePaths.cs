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

    public static KitsunePaths FromEnvironment() =>
        ForUserProfile(Environment.GetEnvironmentVariable("USERPROFILE")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Expands <c>%USERPROFILE%</c> and other environment variables in a configured path.</summary>
    public static string Expand(string path) => Environment.ExpandEnvironmentVariables(path);
}
