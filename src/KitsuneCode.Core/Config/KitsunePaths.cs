namespace KitsuneCode.Core.Config;

/// <summary>Where KitsuneCode keeps its configuration and data: <c>%USERPROFILE%\.config\kitsunecode\</c>, or the folder <c>KITSUNECODE_HOME</c> names.</summary>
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

    public const string HomeVariable = "KITSUNECODE_HOME";

    /// <summary><c>KITSUNECODE_HOME</c> when it is set and not empty (the whole config folder), else <c>~\.config\kitsunecode</c>.</summary>
    public static KitsunePaths FromEnvironment() =>
        Environment.GetEnvironmentVariable(HomeVariable) is { Length: > 0 } home ? new(home) : ForUserProfile(UserProfile);

    /// <summary>Whether this is the default folder, not one chosen with <c>KITSUNECODE_HOME</c>.</summary>
    public bool IsDefault => Root == ForUserProfile(UserProfile).Root;

    /// <summary>Expands <c>%USERPROFILE%</c> (the home folder on Linux too) and other environment variables in a configured path.</summary>
    public static string Expand(string path) =>
        Environment.ExpandEnvironmentVariables(path.Replace("%USERPROFILE%", UserProfile, StringComparison.OrdinalIgnoreCase));
}
