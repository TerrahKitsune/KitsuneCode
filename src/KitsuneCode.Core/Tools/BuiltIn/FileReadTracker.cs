namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// Remembers which files the model has read or written, and the modification time it saw, so write and edit can
/// insist on a read. <paramref name="persist"/> is told of every change so the session can keep it for a resume.
/// </summary>
public sealed class FileReadTracker(Action<string, DateTime>? persist = null)
{
    private readonly Dictionary<string, DateTime> _read = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public void MarkRead(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_read)
        {
            _read[path] = stamp;
        }

        persist?.Invoke(path, stamp);
    }

    /// <summary>Takes what an earlier run of the session saw; a file that has changed since still fails <see cref="CheckCanChange"/>.</summary>
    public void Restore(IEnumerable<(string Path, DateTime LastWriteUtc)> seen)
    {
        lock (_read)
        {
            foreach (var (path, stamp) in seen)
            {
                _read[path] = stamp;
            }
        }
    }

    /// <summary>Null when the file may be changed; otherwise why not.</summary>
    public string? CheckCanChange(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        lock (_read)
        {
            if (!_read.TryGetValue(path, out var seen))
            {
                return $"You must read {path} with the read tool before changing it.";
            }

            if (File.GetLastWriteTimeUtc(path) != seen)
            {
                return $"{path} has changed since it was last read. Read it again before changing it.";
            }
        }
        return null;
    }
}
