using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Sessions;

/// <summary>What starting a child needs: its parent, the folder, and either a new session's agent and model or a stored session to start again.</summary>
public sealed record ChildStart(string ParentId, string Folder, string? Agent, string? Model, string? ResumeId, string? Title = null);

/// <summary>Starts a <c>kc run --cli-interactive --parent</c> process for the session tools and returns the child's session id once it has one.</summary>
public interface IChildLauncher
{
    Task<string> StartAsync(ChildStart start, CancellationToken cancellationToken);

    /// <summary>Whether the child with this session id is a process this launcher started that is still running.</summary>
    bool IsRunning(string sessionId);
}

/// <summary>
/// The children one session has started with the session tools, and the rules for reaching them: only sessions that
/// session started (decision 3), a child that has ended is started again by a send, and one a person has open is not
/// touched. Tools call this; it calls <see cref="SessionControl"/>, the same API as the CLI.
/// </summary>
public sealed class ChildSessions(string callerId, Func<string> folder, SessionControl control, ISessionStore store, IChildLauncher launcher, KitsunePaths paths)
{
    public SessionControl Control => control;

    /// <summary>The child's scratchpad, which its parent may read and write without asking.</summary>
    public string ScratchDir(string childId) => paths.SessionScratchDir(childId);

    /// <summary>The child's stored session; refuses an id that is unknown or not one of this session's children.</summary>
    public SessionInfo Child(string id)
    {
        var info = store.GetSession(id) ?? throw new SessionException($"No session {id}.");
        if (info.ParentId != callerId)
            throw new SessionException($"Session {id} is not one of your children; the session tools only reach sessions you started.");
        return info;
    }

    /// <summary>This session's children, oldest first.</summary>
    public IReadOnlyList<SessionInfo> List() => store.Children(callerId);

    /// <summary>Starts a new child and returns its id; the first message is the caller's to send.</summary>
    public async Task<string> StartAsync(string? agent, string? model, string? title, CancellationToken cancellationToken)
    {
        return await launcher.StartAsync(new ChildStart(callerId, folder(), agent, model, null, title), cancellationToken);
    }

    /// <summary>
    /// Makes sure the child is running under this process: one that is running here is left as it is, one that has ended is
    /// started again on its session, and one a person has open is refused with the usual lock message.
    /// </summary>
    public async Task EnsureRunningAsync(string id, CancellationToken cancellationToken)
    {
        var info = Child(id);
        var status = await control.StatusAsync(id, cancellationToken);
        if (status.Live)
        {
            // Running under the launcher: ours. Live otherwise (a person's window, another process): not to be touched.
            if (!launcher.IsRunning(id)) throw new SessionLockedException(SessionLock.OpenElsewhere(id, status.Pid));
            return;
        }
        await launcher.StartAsync(new ChildStart(callerId, info.Folder, null, null, id), cancellationToken);
    }
}
