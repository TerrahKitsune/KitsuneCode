namespace KitsuneCode.Core.Storage;

public static class Folders
{
    /// <summary>The form sessions are matched by: full path, no trailing separator, case-insensitive on Windows.</summary>
    public static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    public static string Key(string folder) => OperatingSystem.IsWindows() ? Normalize(folder).ToLowerInvariant() : Normalize(folder);
}
