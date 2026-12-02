using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Storage;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Storage;

/// <summary>Move, delete and re-point, the one implementation behind the window and kc sessions.</summary>
public class SessionAdminTests
{
    [Fact]
    public async Task Move_changes_the_folder_and_clears_the_live_process()
    {
        using var h = new SessionHarness();
        string id = await StoredSessionAsync(h);
        using var elsewhere = new TempDir();
        var admin = new SessionAdmin(h.Paths, h.Store);

        Assert.Equal(Folders.Normalize(elsewhere.Path), admin.Move(id, elsewhere.Path));
        var moved = h.Store.GetSession(id)!;
        Assert.Equal(Folders.Normalize(elsewhere.Path), moved.Folder);
        Assert.Null(moved.LivePid);
    }

    [Fact]
    public async Task Move_refuses_a_missing_folder_an_unknown_session_and_one_open_elsewhere()
    {
        using var h = new SessionHarness();
        string id = await StoredSessionAsync(h);
        var admin = new SessionAdmin(h.Paths, h.Store);
        Assert.Contains("does not exist", Assert.Throws<SessionException>(() => admin.Move(id, Path.Combine(h.Dir, "nope"))).Message);
        Assert.Contains("No session", Assert.Throws<SessionException>(() => admin.Move("ses_nope", h.Folder)).Message);

        h.Provider.Text("ok");
        using var open = h.NewSession();
        await open.RunAsync("hi", CancellationToken.None);
        Assert.Throws<SessionLockedException>(() => admin.Move(open.Id, h.Folder));
        Assert.Throws<SessionLockedException>(() => admin.Delete(open.Id));
    }

    [Fact]
    public async Task Delete_removes_the_session_and_returns_what_it_was()
    {
        using var h = new SessionHarness();
        string id = await StoredSessionAsync(h);
        var deleted = new SessionAdmin(h.Paths, h.Store).Delete(id);
        Assert.Equal(id, deleted.Id);
        Assert.Null(h.Store.GetSession(id));
    }

    [Fact]
    public async Task A_project_is_repointed_or_deleted_except_for_sessions_open_elsewhere()
    {
        using var h = new SessionHarness();
        string stored = await StoredSessionAsync(h);
        h.Provider.Text("ok");
        using var open = h.NewSession();
        await open.RunAsync("hi", CancellationToken.None);
        using var elsewhere = new TempDir();
        var admin = new SessionAdmin(h.Paths, h.Store);

        Assert.Throws<SessionLockedException>(() => admin.MoveProject(h.Folder, elsewhere.Path));
        Assert.Equal(h.Store.GetSession(stored)!.Folder, open.WorkingFolder);

        var (deleted, skipped) = admin.DeleteProject(h.Folder);
        Assert.Equal(1, deleted);
        Assert.Equal([open.Id], skipped);
        Assert.Null(h.Store.GetSession(stored));
        Assert.NotNull(h.Store.GetSession(open.Id));
    }

    private static async Task<string> StoredSessionAsync(SessionHarness h)
    {
        h.Provider.Text("ok");
        using var session = h.NewSession();
        await session.RunAsync("hello", CancellationToken.None);
        return session.Id;
    }
}
