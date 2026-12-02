using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary>Which files the model has read or written lives with the session, so a resumed one doesn't ask for a re-read.</summary>
public class FileReadStateTests
{
    [Fact]
    public async Task A_file_read_or_written_before_a_resume_can_be_edited_after_it_without_a_new_read()
    {
        using var h = new SessionHarness();
        string read = Path.Combine(h.Folder, "read.txt"), written = Path.Combine(h.Folder, "written.txt");
        File.WriteAllText(read, "one two");
        string id = await StartedSessionAsync(h, session =>
        {
            Assert.False(new ReadTool(session.FilesRead, 51200).ExecuteAsync(Args(new { filePath = read }), Context(h), CancellationToken.None).Result.IsError);
            Assert.False(new WriteTool(session.FilesRead).ExecuteAsync(Args(new { filePath = written, content = "alpha" }), Context(h), CancellationToken.None).Result.IsError);
        });

        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.Null(resumed.FilesRead.CheckCanChange(read));
        Assert.Null(resumed.FilesRead.CheckCanChange(written));
        var edit = await new EditTool(resumed.FilesRead).ExecuteAsync(Args(new { filePath = read, oldString = "one", newString = "1" }), Context(h), CancellationToken.None);
        Assert.False(edit.IsError, edit.Output);
        Assert.Equal("1 two", File.ReadAllText(read));
    }

    [Fact]
    public async Task A_file_changed_outside_the_model_after_the_resume_still_needs_a_new_read()
    {
        using var h = new SessionHarness();
        string path = Path.Combine(h.Folder, "f.txt");
        File.WriteAllText(path, "one");
        string id = await StartedSessionAsync(h, session => session.FilesRead.MarkRead(path));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.Contains("has changed since it was last read", resumed.FilesRead.CheckCanChange(path));
    }

    [Fact]
    public async Task A_file_the_session_never_read_is_still_refused_after_a_resume()
    {
        using var h = new SessionHarness();
        string path = Path.Combine(h.Folder, "g.txt");
        File.WriteAllText(path, "one");
        string id = await StartedSessionAsync(h, _ => { });
        using var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null);
        Assert.Contains("must read", resumed.FilesRead.CheckCanChange(path));
    }

    [Fact]
    public async Task Undo_keeps_what_was_read_and_a_new_read_after_a_resume_updates_the_stamp()
    {
        using var h = new SessionHarness();
        string path = Path.Combine(h.Folder, "h.txt");
        File.WriteAllText(path, "one");
        string id = await StartedSessionAsync(h, session =>
        {
            session.FilesRead.MarkRead(path);
            session.UndoLastTurn();
            Assert.Null(session.FilesRead.CheckCanChange(path));
        });

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        string again;
        using (var resumed = AgentSession.Resume(h.Services(), h.Sink, id, null, null))
        {
            Assert.NotNull(resumed.FilesRead.CheckCanChange(path));
            resumed.FilesRead.MarkRead(path);
            again = resumed.Id;
        }
        using var third = AgentSession.Resume(h.Services(), h.Sink, again, null, null);
        Assert.Null(third.FilesRead.CheckCanChange(path));
    }

    private static ToolContext Context(SessionHarness h) => new() { SessionId = "s", WorkingFolder = h.Folder, SessionLogDir = Path.Combine(h.Dir, "log"), CallId = "c" };

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static async Task<string> StartedSessionAsync(SessionHarness h, Action<AgentSession> use)
    {
        h.Provider.Text("ok");
        using var session = h.NewSession();
        await session.RunAsync("hello", CancellationToken.None);
        use(session);
        return session.Id;
    }
}
