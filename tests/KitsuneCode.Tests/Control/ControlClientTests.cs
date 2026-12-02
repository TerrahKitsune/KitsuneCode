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
