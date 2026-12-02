using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

public class HistoryTests
{
    [Fact]
    public async Task Clear_empties_the_session_but_keeps_it_with_its_title_and_the_next_request_is_fresh()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one").Text("two");
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            await session.RunAsync("first question", CancellationToken.None);
            session.Clear();
            Assert.Empty(session.Messages);
            Assert.Empty(h.Store.Messages(id));
            Assert.Empty(h.Store.Usage(id));
            await session.RunAsync("after clearing", CancellationToken.None);
        }
        Assert.Equal(["after clearing"], h.Provider.Requests[1].Messages.Select(m => m.Text));
        Assert.Equal("first question", h.Store.GetSession(id)!.Title);
    }

    [Fact]
    public async Task A_cleared_session_is_kept_listed_and_survives_closing_and_the_empty_session_rule()
    {
        using var h = new SessionHarness();
        h.Provider.Text("one");
        string id;
        using (var session = h.NewSession())
        {
            id = session.Id;
            await session.RunAsync("hello", CancellationToken.None);
            session.Clear();
            Assert.Contains(h.Store.ListSessions(h.Folder), s => s.Id == id);
        }
        var kept = Assert.Single(h.Store.ListSessions(h.Folder));
        Assert.Equal(id, kept.Id);
        Assert.Equal(0, kept.MessageCount);
        Assert.Equal("hello", kept.Title);
    }

    [Fact]
    public async Task Undo_removes_exactly_the_last_turn_and_the_kept_history_is_a_prefix_of_what_was_sent()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new FileTool("edit"));
        h.Provider.Text("answer one")
            .ToolCall("edit", Args(@"C:\w\a.txt"), "c1").ToolCall("edit", Args(@"C:\w\a.txt"), "c2").Text("answer two")
            .Text("answer three");
        using var session = h.NewSession();
        await session.RunAsync("one", CancellationToken.None);
        await session.RunAsync("two", CancellationToken.None);
        var before = h.Provider.Requests[^1].Messages.Select(m => m.Id).ToList();
        int messagesBefore = session.Messages.Count;

        Assert.Equal(new TurnToUndo("two", messagesBefore - 2), session.LastTurn());
        Assert.Equal(messagesBefore, session.Messages.Count);
        var undone = session.UndoLastTurn();

        Assert.Equal("two", undone!.Prompt);
        Assert.Equal([@"C:\w\a.txt"], undone.ChangedFiles);
        Assert.Equal(2, session.Messages.Count);
        Assert.Equal(["one", "answer one"], session.Messages.Select(m => m.Text));
        Assert.Equal(2, h.Store.Messages(session.Id).Count);
        Assert.True(messagesBefore > 2);
        Assert.Single(h.Store.Usage(session.Id));

        await session.RunAsync("two again", CancellationToken.None);
        var after = h.Provider.Requests[^1].Messages.Select(m => m.Id).ToList();
        Assert.Equal(before.Take(2), after.Take(2));
    }

    [Fact]
    public async Task Two_undos_remove_two_turns_and_a_third_has_nothing_to_undo()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("b");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        await session.RunAsync("second", CancellationToken.None);

        Assert.Equal("second", session.UndoLastTurn()!.Prompt);
        Assert.Equal("first", session.UndoLastTurn()!.Prompt);
        Assert.Empty(session.Messages);
        Assert.Null(session.LastTurn());
        Assert.Null(session.UndoLastTurn());
        Assert.True(h.Store.GetSession(session.Id)!.Started);
    }

    [Fact]
    public async Task Undo_takes_back_a_prompt_the_last_run_never_stored_before_the_stored_turn()
    {
        using var h = new SessionHarness();
        h.Provider.Text("a").Text("c");
        using var session = h.NewSession();
        await session.RunAsync("first", CancellationToken.None);
        string away = h.Folder + "-away";
        Directory.Move(h.Folder, away);
        try
        {
            await session.RunAsync("second", CancellationToken.None);
        }
        finally
        {
            Directory.Move(away, h.Folder);
        }

        Assert.Equal(new TurnToUndo("second", 0), session.LastTurn());
        var undone = session.UndoLastTurn();
        Assert.Equal("second", undone!.Prompt);
        Assert.Empty(undone.ChangedFiles);
        Assert.Equal(["first", "a"], session.Messages.Select(m => m.Text));
        Assert.Equal(new TurnToUndo("first", 2), session.LastTurn());

        Directory.Move(h.Folder, away);
        try
        {
            await session.RunAsync("lost", CancellationToken.None);
        }
        finally
        {
            Directory.Move(away, h.Folder);
        }
        await session.RunAsync("third", CancellationToken.None);
        Assert.Equal(new TurnToUndo("third", 2), session.LastTurn());
    }

    [Fact]
    public async Task Undo_only_lists_files_changed_by_write_and_edit()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new FileTool("write"));
        h.Tools.Add(new FileTool("read"));
        h.Provider.ToolCall("write", Args(@"C:\w\new.txt"), "c1").ToolCall("read", Args(@"C:\w\old.txt"), "c2").Text("done");
        using var session = h.NewSession();
        await session.RunAsync("make it", CancellationToken.None);

        Assert.Equal([@"C:\w\new.txt"], session.UndoLastTurn()!.ChangedFiles);
    }

    private static string Args(string path) => JsonSerializer.Serialize(new { filePath = path });

    private sealed class FileTool(string name) : ITool
    {
        public string Name => name;
        public string Description => "Pretends to change a file.";
        public JsonElement Parameters => JsonDocument.Parse("""{"type":"object","properties":{"filePath":{"type":"string"}}}""").RootElement;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(new ToolResult("done"));
    }
}
