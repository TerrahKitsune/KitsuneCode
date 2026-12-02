using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Agent;

/// <summary><c>/cd</c>: these change the process's working folder, so they run alone and put it back.</summary>
[Collection("ui")]
public sealed class ChangeFolderTests : IDisposable
{
    private readonly string _processFolder = Directory.GetCurrentDirectory();

    public void Dispose() => Directory.SetCurrentDirectory(_processFolder);

    [Fact]
    public async Task Cd_moves_the_session_and_everything_that_resolves_against_its_folder()
    {
        using var h = new SessionHarness();
        string repo = Path.Combine(h.Dir, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "notes.txt"), "in the repo");
        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "Repo rules.");
        h.Tools.Add(new ReadTool(new FileReadTracker(), 51200));
        h.Provider.Text("first").ToolCall("read", """{"filePath":"notes.txt"}""").Text("done");
        using var session = h.NewSession("build");
        await session.RunAsync("hello", CancellationToken.None);
        string before = session.WorkingFolder;

        var controller = new SessionController(session);
        controller.Execute(new ChangeFolder(Path.GetRelativePath(before, repo)));

        Assert.Equal(repo, session.WorkingFolder);
        Assert.Equal(repo, Directory.GetCurrentDirectory(), ignoreCase: true);
        Assert.Equal([session.Id], h.Store.ListSessions(repo).Select(s => s.Id));
        Assert.Empty(h.Store.ListSessions(before));

        await session.RunAsync("read the notes", CancellationToken.None);
        var request = h.Provider.Requests[1];
        Assert.Contains($"Working folder: {repo}", request.SystemPrompt);
        Assert.Contains("Git: not a repository", request.SystemPrompt);
        Assert.Contains("# Instructions from AGENTS.md\n\nRepo rules.", request.SystemPrompt);
        Assert.Equal($"Working folder changed from {before} to {repo}.", request.Messages[2].Text);
        Assert.StartsWith("1: in the repo", h.Store.Messages(session.Id).SelectMany(m => m.ToolCalls).Single().Output);

        var note = SessionExporter.Export(h.Store, session.Id)["messages"]![2]!;
        Assert.True((bool)note["info"]!["synthetic"]!);
        Assert.Equal($"Working folder changed from {before} to {repo}.", (string?)note["parts"]![0]!["text"]);
    }

    [Fact]
    public void A_missing_folder_and_a_running_turn_are_refused()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        using var session = h.NewSession();
        var controller = new SessionController(session);
        Assert.Throws<SessionException>(() => controller.Execute(new ChangeFolder("no-such-folder")));
        Assert.Equal(h.Folder, session.WorkingFolder);

        controller.Execute(new SendMessage("go"));
        Assert.Throws<SessionException>(() => controller.Execute(new ChangeFolder(h.Dir)));
        controller.Execute(new CancelRun());
    }

    [Fact]
    public void Home_and_environment_variables_expand()
    {
        using var h = new SessionHarness();
        using var session = h.NewSession();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, session.ChangeFolder("~"), ignoreCase: true);
        Assert.Equal(home, session.ChangeFolder("%USERPROFILE%"), ignoreCase: true);
    }

    [Fact]
    public void Cd_leaves_the_session_where_it_was_when_the_agent_cannot_be_loaded_from_the_new_folder()
    {
        OnlyOn.Windows();
        using var h = new SessionHarness();
        string repo = Path.Combine(h.Dir, "repo");
        Directory.CreateDirectory(repo);
        using var session = h.NewSession("build");
        string before = session.WorkingFolder;

        // A context file that cannot be read (here: held open by another process) makes loading the agent from the new folder fail.
        using var held = new FileStream(Path.Combine(repo, "AGENTS.md"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<Exception>(() => session.ChangeFolder(repo));

        Assert.Equal(before, session.WorkingFolder);
        Assert.Equal(before, Directory.GetCurrentDirectory(), ignoreCase: true);
        Assert.Equal(before, h.Store.GetSession(session.Id)!.Folder, ignoreCase: true);
    }
}
