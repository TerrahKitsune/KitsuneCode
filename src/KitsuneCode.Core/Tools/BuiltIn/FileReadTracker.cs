namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>Remembers which files the model has read this session, so write and edit can insist on it.</summary>
public sealed class FileReadTracker
{
    readonly Dictionary<string, DateTime> _read = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public void MarkRead(string path)
    {
        lock (_read) _read[path] = File.GetLastWriteTimeUtc(path);
    }

    /// <summary>Null when the file may be changed; otherwise why not.</summary>
    public string? CheckCanChange(string path)
    {
        if (!File.Exists(path)) return null;
        lock (_read)
        {
            if (!_read.TryGetValue(path, out var seen))
                return $"You must read {path} with the read tool before changing it.";
            if (File.GetLastWriteTimeUtc(path) != seen)
                return $"{path} has changed since it was last read. Read it again before changing it.";
        }
        return null;
    }
}
