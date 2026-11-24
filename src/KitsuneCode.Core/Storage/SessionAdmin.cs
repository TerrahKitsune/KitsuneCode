using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Storage;

/// <summary>
/// Moving, deleting and re-pointing stored sessions, for the full-screen view and <c>kc sessions</c> alike. A session open
/// in another kc is never touched; the session a front end has open itself must be closed before it is changed here.
/// </summary>
public sealed class SessionAdmin(KitsunePaths paths, ISessionStore store)
{
    public SessionInfo Get(string id) => store.GetSession(id) ?? throw new SessionException($"No session {id}.");

    /// <summary>The normalized form of <paramref name="folder"/>, which must exist.</summary>
    public static string ExistingFolder(string folder)
    {
        string normalized = Folders.Normalize(folder);
        return Directory.Exists(normalized) ? normalized : throw new SessionException($"Folder {normalized} does not exist.");
    }

    /// <summary>Throws <see cref="SessionLockedException"/> when another kc has the session open.</summary>
    public void RefuseIfOpen(string id)
    {
        if (SessionLock.Refusal(paths, store, id) is { } refusal) throw new SessionLockedException(refusal);
    }

    /// <summary>Deletes a session and returns what it was.</summary>
    public SessionInfo Delete(string id)
    {
        var session = Get(id);
        RefuseIfOpen(id);
        store.DeleteSession(id);
        return session;
    }

    /// <summary>Moves a session to an existing folder and returns the folder.</summary>
    public string Move(string id, string folder)
    {
        string target = ExistingFolder(folder);
        var session = Get(id);
        RefuseIfOpen(id);
        session.Folder = target;
        session.LivePid = null;
        store.UpdateSession(session);
        return target;
    }

    /// <summary>Re-points every session of <paramref name="from"/> to an existing folder; returns how many moved and where.</summary>
    public (int Moved, string Target) MoveProject(string from, string to)
    {
        string target = ExistingFolder(to);
        foreach (var session in store.ListSessions(from)) RefuseIfOpen(session.Id);
        return (store.MoveFolder(from, target), target);
    }

    /// <summary>Deletes the sessions of a folder that no other kc has open; returns the count deleted and the ids skipped.</summary>
    public (int Deleted, IReadOnlyList<string> Skipped) DeleteProject(string folder)
    {
        int deleted = 0;
        var skipped = new List<string>();
        foreach (var session in store.ListSessions(folder))
        {
            if (SessionLock.Refusal(paths, store, session.Id) is not null) { skipped.Add(session.Id); continue; }
            store.DeleteSession(session.Id);
            deleted++;
        }
        return (deleted, skipped);
    }
}
