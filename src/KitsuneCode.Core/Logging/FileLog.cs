namespace KitsuneCode.Core.Logging;

/// <summary>An append-only, timestamped text log. Callers pass secret references, never resolved values.</summary>
public sealed class FileLog(string path)
{
    private readonly Lock _gate = new();

    public string Path { get; } = path;

    public void Write(string message)
    {
        lock (_gate)
        {
            // A log that can't be written is no reason to fail what is being logged.
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Write(string message, Exception error) => Write($"{message}: {error.GetType().Name}: {error.Message}");
}
