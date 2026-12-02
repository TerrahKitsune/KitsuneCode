using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Tests.Agent;

[Collection("ui")]
public class SyntheticNoteTests
{
    [Fact]
    public void Only_a_real_message_starts_a_session_in_the_store()
    {
        using var h = new SessionHarness();
        h.Store.CreateSession(new SessionInfo { Id = "s", Folder = h.Folder });
        h.Store.AppendMessage(User("s", "Working folder changed from a to b.", synthetic: true));
        Assert.False(h.Store.GetSession("s")!.Started);
        Assert.Empty(h.Store.ListSessions(h.Folder));

        h.Store.AppendMessage(User("s", "hello", synthetic: false));
        Assert.True(h.Store.GetSession("s")!.Started);
        Assert.Single(h.Store.ListSessions(h.Folder));
    }

    [Fact]
    public void A_session_that_only_changed_folder_is_still_empty_and_is_removed_when_closed()
    {
        using var h = new SessionHarness();
        string other = Path.Combine(h.Dir, "other");
        Directory.CreateDirectory(other);
        string processFolder = Directory.GetCurrentDirectory();
        try
        {
            string id;
            using (var session = h.NewSession())
            {
                id = session.Id;
                session.ChangeFolder(other);
                Assert.Single(session.Messages);
                Assert.Empty(h.Store.ListSessions(other));
                Assert.Empty(h.Store.ListProjects());
            }
            Assert.Null(h.Store.GetSession(id));
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    [Fact]
    public async Task A_folder_change_after_a_real_message_keeps_the_session_and_its_title()
    {
        using var h = new SessionHarness();
        h.Provider.Text("answer");
        string other = Path.Combine(h.Dir, "other");
        Directory.CreateDirectory(other);
        string processFolder = Directory.GetCurrentDirectory();
        try
        {
            string id;
            using (var session = h.NewSession())
            {
                id = session.Id;
                await session.RunAsync("a real prompt", CancellationToken.None);
                session.ChangeFolder(other);
            }
            var kept = Assert.Single(h.Store.ListSessions(other));
            Assert.Equal(id, kept.Id);
            Assert.Equal("a real prompt", kept.Title);
        }
        finally
        {
            Directory.SetCurrentDirectory(processFolder);
        }
    }

    [Fact]
    public void A_session_without_a_title_shows_a_placeholder()
    {
        Assert.Equal("(untitled)", new SessionInfo { Id = "s", Folder = "C:\\" }.DisplayTitle);
        Assert.Equal("named", new SessionInfo { Id = "s", Folder = "C:\\", Title = "named" }.DisplayTitle);
    }

    private static Message User(string id, string text, bool synthetic) =>
        new() { SessionId = id, Role = Role.User, AgentHash = "a", Model = new ModelRef("local", "llama", "local"), Synthetic = synthetic, Parts = { new TextPart { Text = text } } };
}
