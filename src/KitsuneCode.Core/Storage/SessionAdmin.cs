using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Storage;

/// <summary>
/// Moving, deleting and re-pointing stored sessions, for the full-screen view and <c>kc sessions</c> alike. A session open
/// in another kc is never touched; the session a front end has open itself must be closed before it is changed here.
/// </summary>
public sealed class SessionAdmin(KitsunePaths paths, ISessionStore store)
{
    /// <summary>The normalized form of <paramref name="folder"/>, which must exist.</summary>
    public static string ExistingFolder(string folder)
    {
        string normalized = Folders.Normalize(folder);
        return Directory.Exists(normalized) ? normalized : throw new SessionException($"Folder {normalized} does not exist.");
    }

    public SessionInfo Get(string id) => store.GetSession(id) ?? throw new SessionException($"No session {id}.");

    /// <summary>Throws <see cref="SessionLockedException"/> when another kc has the session open.</summary>
    public void RefuseIfOpen(string id)
    {
        if (SessionLock.Refusal(paths, store, id) is { } refusal)
        {
            throw new SessionLockedException(refusal);
        }
    }

    /// <summary>Deletes a session, its log folder (log, full tool outputs, images) and what only it used, and returns what it was.</summary>
    public SessionInfo Delete(string id)
    {
        var session = Get(id);
        using (Hold(id))
        {
            store.DeleteSession(id);
        }

        RemoveLogs(id);
        return session;
    }

    /// <summary>Deletes the sessions that were never started, are an hour old and are open in no kc, with their log folders; returns how many.</summary>
    public int DeleteAbandoned()
    {
        var ids = store.DeleteAbandonedSessions(id => SessionLock.IsHeld(paths.SessionLogDir(id)));
        foreach (var id in ids)
        {
            paths.DeleteSessionLogs(id);
        }

        return ids.Count;
    }

    /// <summary>Moves a session to an existing folder and returns the folder.</summary>
    public string Move(string id, string folder)
    {
        string target = ExistingFolder(folder);
        var session = Get(id);
        using var held = Hold(id);
        session.Folder = target;
        session.LivePid = null;
        store.UpdateSession(session);
        return target;
    }

    /// <summary>Re-points every session of <paramref name="from"/> to an existing folder; returns how many moved and where.</summary>
    public (int Moved, string Target) MoveProject(string from, string to)
    {
        string target = ExistingFolder(to);
        foreach (var session in store.ListSessions(from))
        {
            RefuseIfOpen(session.Id);
        }

        return (store.MoveFolder(from, target), target);
    }

    /// <summary>Deletes the sessions of a folder that no other kc has open; returns the count deleted and the ids skipped.</summary>
    public (int Deleted, IReadOnlyList<string> Skipped) DeleteProject(string folder)
    {
        int deleted = 0;
        var skipped = new List<string>();
        foreach (var session in store.ListSessions(folder))
        {
            SessionLock? held = SessionLock.TryAcquire(paths.SessionLogDir(session.Id));
            if (held is null)
            {
                skipped.Add(session.Id);
                continue;
            }
            using (held)
            {
                store.DeleteSession(session.Id);
            }

            RemoveLogs(session.Id);
            deleted++;
        }
        return (deleted, skipped);
    }

    /// <summary>Takes the session's lock for the duration of a change, so no kc can open it between the check and the change.</summary>
    private SessionLock Hold(string id) =>
        SessionLock.TryAcquire(paths.SessionLogDir(id)) ?? throw new SessionLockedException(SessionLock.OpenElsewhere(id, store.GetSession(id)?.LivePid));

    /// <summary>Removes the log folder of a session whose row is already gone; a folder that stays is reported, not left unmentioned.</summary>
    private void RemoveLogs(string id)
    {
        if (!paths.DeleteSessionLogs(id))
        {
            throw new IOException($"Deleted session {id}, but its log folder {paths.SessionLogDir(id)} could not be removed completely; remove it by hand.");
        }
    }
}
