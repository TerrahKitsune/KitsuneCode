using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Storage;

/// <summary>
/// The lock that makes a session open in one <c>kc</c> at a time: <c>logs/&lt;session id&gt;/session.lock</c>, opened
/// with <see cref="FileShare.None"/>. The operating system drops it when the process ends, however it ends, so a lock
/// is never left behind; this works the same on Windows and Linux.
/// </summary>
public sealed class SessionLock : IDisposable
{
    public const string FileName = "session.lock";

    readonly FileStream _file;

    SessionLock(FileStream file) => _file = file;

    static string FilePath(string sessionLogDir) => Path.Combine(sessionLogDir, FileName);

    /// <summary>
    /// Takes the lock, or returns null when another process (or handle) holds it. A few quick retries ride out an
    /// <see cref="IsHeld"/> probe, which holds the file for an instant and must not make a free session look taken.
    /// </summary>
    public static SessionLock? TryAcquire(string sessionLogDir)
    {
        Directory.CreateDirectory(sessionLogDir);
        for (int attempt = 1; ; attempt++)
        {
            try { return new SessionLock(new FileStream(FilePath(sessionLogDir), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException) when (attempt < ProbeRetries) { Thread.Sleep(ProbeRetryDelay); }
            catch (IOException) { return null; }
        }
    }

    const int ProbeRetries = 5;
    const int ProbeRetryDelay = 10;

    /// <summary>
    /// Whether the lock is held: the live check. It takes the lock for an instant and gives it back, so it is
    /// never a way of holding one.
    /// <paramref name="retry"/> false answers at once, without the pause that rides out another probe: for a thread that must not sleep, at the price of
    /// an occasional "held" for a session that is free.
    /// </summary>
    public static bool IsHeld(string sessionLogDir, bool retry = true)
    {
        string path = FilePath(sessionLogDir);
        for (int attempt = 1; ; attempt++)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            // Another probe holds the file for an instant too, and must not make a free session look taken.
            catch (IOException) when (retry && attempt < ProbeRetries) { Thread.Sleep(ProbeRetryDelay); }
            catch (IOException) { return true; }
        }
    }

    /// <summary>The refusal text for a session that is open elsewhere, or null when its lock is free.</summary>
    public static string? Refusal(KitsunePaths paths, ISessionStore store, string sessionId) =>
        IsHeld(paths.SessionLogDir(sessionId)) ? OpenElsewhere(sessionId, store.GetSession(sessionId)?.LivePid) : null;

    public static string OpenElsewhere(string sessionId, int? pid) =>
        $"Session {sessionId} is open in another kc{(pid is { } p ? $" (pid {p})" : "")}.";

    public void Dispose() => _file.Dispose();
}

/// <summary>The session is open in another <c>kc</c>.</summary>
public sealed class SessionLockedException(string message) : SessionException(message);

/// <summary>The session database is from a newer <c>kc</c> than this one and may not be written to.</summary>
public sealed class SessionDatabaseException(string message) : SessionException(message);
