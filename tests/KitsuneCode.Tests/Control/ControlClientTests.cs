using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Tests.Control;

/// <summary>How the client takes what a session's control pipe sends back.</summary>
public class ControlClientTests
{
    [Fact]
    public async Task A_reply_that_is_not_JSON_is_a_refusal_not_a_crash() =>
        Assert.Equal("The session sent an answer that is not a JSON object.", await RequestAnsweredWithAsync("not json at all"));

    [Fact]
    public async Task A_reply_whose_ok_is_not_a_boolean_is_a_refusal() =>
        Assert.Equal("The session refused the request.", await RequestAnsweredWithAsync("""{"ok":"yes"}"""));

    [Fact]
    public async Task A_refusal_carries_the_sessions_reason() =>
        Assert.Equal("no way", await RequestAnsweredWithAsync("""{"ok":false,"error":"no way"}"""));

    [Fact]
    public async Task A_stream_that_ends_with_a_closed_event_ended_as_it_should()
    {
        string[] events = ["""{"type":"notice","text":"hi"}""", """{"type":"closed","ts":"2026-01-01T00:00:00.000Z"}"""];

        var (heard, refusal) = await FollowAnsweredWithAsync(events);

        Assert.Equal(events, heard);
        Assert.Null(refusal);
    }

    [Fact]
    public async Task A_stream_that_ends_without_a_closed_event_is_reported_after_its_lines_are_handed_over()
    {
        string[] events = ["""{"type":"notice","text":"hi"}"""];

        var (heard, refusal) = await FollowAnsweredWithAsync(events);

        Assert.Equal(events, heard);
        Assert.Contains("went away", refusal);
    }

    [Fact]
    public async Task A_follow_that_a_session_never_accepts_is_given_up_instead_of_hanging()
    {
        var token = TestContext.Current.CancellationToken;
        string id = "ses_clienttest" + Guid.NewGuid().ToString("N")[..8];
        await using var server = new NamedPipeServerStream(ControlProtocol.PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connected = server.WaitForConnectionAsync(token);

        var refusal = await Assert.ThrowsAsync<SessionException>(() => ControlClient.FollowAsync(
            id,
            new JsonObject { ["cmd"] = "events" },
            _ => Task.CompletedTask,
            token,
            TimeSpan.FromMilliseconds(300)));

        await connected;
        Assert.StartsWith($"Session {id} is open, but did not answer within", refusal.Message);
    }

    [Fact]
    public void A_wait_with_a_timeout_gives_the_session_that_long_and_a_margin_to_answer_and_one_without_waits_for_ever()
    {
        var margin = TimeSpan.FromSeconds(10);

        Assert.Equal(TimeSpan.FromSeconds(70), SessionControl.WaitReplyTimeout(TimeSpan.FromMinutes(1), margin));
        Assert.Equal(margin, SessionControl.WaitReplyTimeout(TimeSpan.Zero, margin));
        Assert.Equal(Timeout.InfiniteTimeSpan, SessionControl.WaitReplyTimeout(null, margin));
    }

    /// <summary>Serves an accepted follow with the given event lines on the pipe of a made-up session, then drops the connection.</summary>
    private static async Task<(List<string> Heard, string? Refusal)> FollowAnsweredWithAsync(string[] events)
    {
        var token = TestContext.Current.CancellationToken;
        string id = "ses_clienttest" + Guid.NewGuid().ToString("N")[..8];
        var server = new NamedPipeServerStream(ControlProtocol.PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Task.Run(
            async () =>
            {
                await using (server)
                {
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                    await reader.ReadLineAsync(token);
                    string sent = string.Concat(new[] { """{"ok":true,"events":true}""" }.Concat(events).Select(line => line + "\n"));
                    await server.WriteAsync(Encoding.UTF8.GetBytes(sent), token);
                    await server.FlushAsync(token);
                }
            },
            token);
        var heard = new List<string>();
        string? refusal = null;
        try
        {
            await ControlClient.FollowAsync(
                id,
                new JsonObject { ["cmd"] = "events" },
                line =>
                {
                    heard.Add(line);
                    return Task.CompletedTask;
                },
                token);
        }
        catch (SessionException e)
        {
            refusal = e.Message;
        }

        await serving;
        return (heard, refusal);
    }

    /// <summary>Serves one canned line on the pipe of a made-up session.</summary>
    private static async Task<string> RequestAnsweredWithAsync(string line)
    {
        string id = "ses_clienttest" + Guid.NewGuid().ToString("N")[..8];
        await using var server = new NamedPipeServerStream(ControlProtocol.PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serving = Task.Run(
            async () =>
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                using var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                await reader.ReadLineAsync(TestContext.Current.CancellationToken);
                await server.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), TestContext.Current.CancellationToken);
                await server.FlushAsync(TestContext.Current.CancellationToken);
            },
            TestContext.Current.CancellationToken);
        try
        {
            await ControlClient.RequestAsync(id, new JsonObject { ["cmd"] = "status" }, TestContext.Current.CancellationToken);
            return "accepted";
        }
        catch (SessionException e)
        {
            return e.Message;
        }
        finally
        {
            await serving;
        }
    }
}
