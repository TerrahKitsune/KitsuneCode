namespace KitsuneCode.Core.Logging;

/// <summary>An append-only, timestamped text log. Callers pass secret references, never resolved values.</summary>
public sealed class FileLog(string path)
{
    readonly Lock _gate = new();

    public string Path { get; } = path;

    public void Write(string message)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
    }

    public void Write(string message, Exception error) => Write($"{message}: {error.GetType().Name}: {error.Message}");
}
