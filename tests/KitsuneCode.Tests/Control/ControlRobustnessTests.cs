using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Control;

/// <summary>What the control pipe, the session lock and session deletion do when something around them is not as expected.</summary>
public class ControlRobustnessTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void A_pipe_that_cannot_be_created_is_an_IOException_whatever_the_reason()
    {
        OnlyOn.Windows();
        Assert.ThrowsAny<IOException>(() => ControlProtocol.CreateServer(new string((char)120, 400)));
    }

    [Fact]
    public async Task A_session_that_accepts_a_request_and_never_answers_does_not_hang_the_command()
    {
        string id = "ses_silent" + Guid.NewGuid().ToString("N")[..8];
        await using var server = ControlProtocol.CreateServer(id);
        var accepted = server.WaitForConnectionAsync(Token);

        var error = await Assert.ThrowsAsync<SessionException>(() =>
            ControlClient.RequestAsync(id, new JsonObject { ["cmd"] = "status" }, Token, TimeSpan.FromMilliseconds(300)));

        Assert.Contains("did not answer", error.Message);
        await accepted;
    }

    static async Task<JsonObject?> RawRequestAsync(string sessionId, string line)
    {
        await using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName(sessionId), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, Token);
        var writer = ControlProtocol.Writer(pipe); // not disposed: closing it would flush into a pipe the server has already dropped
        using var reader = ControlProtocol.Reader(pipe);
        try { await writer.WriteLineAsync(line.AsMemory(), Token); }
        catch (IOException) { } // the server may have answered and closed before all of it was sent
        return await reader.ReadLineAsync(Token) is { } reply ? JsonNode.Parse(reply)!.AsObject() : null;
    }

    [Theory]
    [InlineData("{\"cmd\":1}")]
    [InlineData("{\"cmd\":null}")]
    [InlineData("[1]")]
    public async Task A_request_without_a_text_cmd_gets_an_error_reply(string request)
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var server = new ControlServer(session.Id, new ControlTarget(session, () => false, null, (_, _) => Task.FromResult(ControlTarget.Started), _ => Task.FromResult(ControlTarget.NothingRunning)), events);

        var reply = await RawRequestAsync(session.Id, request);

        Assert.False((bool)reply!["ok"]!);
        Assert.Contains("cmd", (string)reply["error"]!);
    }

    [Fact]
    public async Task A_request_of_more_than_a_megabyte_is_dropped_not_buffered_and_not_answered_to_a_client_still_writing()
    {
        using var h = new SessionHarness();
        var events = new EventBroadcaster(h.Sink);
        using var session = AgentSession.Create(h.Services(), events, h.Folder, null, null);
        using var server = new ControlServer(session.Id, new ControlTarget(session, () => false, null, (_, _) => Task.FromResult(ControlTarget.Started), _ => Task.FromResult(ControlTarget.NothingRunning)), events);

        var reply = await RawRequestAsync(session.Id, "{\"cmd\":\"send\",\"text\":\"" + new string('x', 1_300_000) + "\"}");

        Assert.Null(reply);
    }

    [Fact]
    public async Task Two_probes_of_a_free_session_lock_never_make_it_look_held()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("s");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, SessionLock.FileName), "");

        var probes = Enumerable.Range(0, 2).Select(_ => Task.Run(() => Enumerable.Range(0, 400).Count(_ => SessionLock.IsHeld(folder)), Token)).ToArray();

        var held = await Task.WhenAll(probes);
        Assert.Equal(0, held.Sum());
    }

    [Fact]
    public async Task Deleting_a_session_removes_its_log_folder_too()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        string id;
        using (var session = h.NewSession())
        {
            await session.RunAsync("hello", CancellationToken.None);
            id = session.Id;
        }
        string logs = h.Paths.SessionLogDir(id);
        File.WriteAllText(Path.Combine(logs, "tool-output.txt"), "full output");
        Assert.True(Directory.Exists(logs));

        new SessionAdmin(h.Paths, h.Store).Delete(id);

        Assert.False(Directory.Exists(logs));
        Assert.Null(h.Store.GetSession(id));
    }

    [Fact]
    public async Task A_session_nothing_was_sent_in_leaves_no_log_folder_behind()
    {
        using var h = new SessionHarness();
        string id;
        string logs;
        using (var session = h.NewSession())
        {
            id = session.Id;
            logs = h.Paths.SessionLogDir(id);
            session.Notify("something to log");
            Assert.True(Directory.Exists(logs));
        }

        Assert.False(Directory.Exists(logs));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_approval_text_for_remote_approvers_names_the_sessions_folder_not_the_processs()
    {
        var pending = new PendingInput();
        var ask = pending.WrapPermission(null);
        string session = Path.Combine(Path.GetTempPath(), "kc-approval-" + Guid.NewGuid().ToString("N")[..8]);
        var input = JsonSerializer.SerializeToElement(new { filePath = "notes.txt", content = "x" });

        var answered = ask.AskAsync(new PermissionRequest("write", input, "write", WorkingFolder: session), Token);
        for (int i = 0; i < 200 && pending.List().Count == 0; i++) await Task.Delay(10, Token);
        var info = pending.List().Single();
        string text = (string)info.Details["text"]!;
        pending.Answer(info.Id, PendingAnswers.Permission("deny"));
        await answered;

        Assert.Contains(session, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OUTSIDE", text);
    }
}
