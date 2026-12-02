using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>Talks to a live session's control pipe (see <see cref="ControlProtocol"/>).</summary>
public static class ControlClient
{
    /// <summary>How long a session may take to answer a request that doesn't wait for anything: a suspended kc must not hang the command.</summary>
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Sends one request and returns the reply; a refusal is a <see cref="SessionException"/>. The reply has <paramref name="replyTimeout"/>
    /// (<see cref="ReplyTimeout"/> when null; <see cref="Timeout.InfiniteTimeSpan"/> for a request that waits for the session).
    /// </summary>
    public static async Task<JsonObject> RequestAsync(string sessionId, JsonObject request, CancellationToken cancellationToken, TimeSpan? replyTimeout = null)
    {
        await using var pipe = await ConnectAsync(sessionId, cancellationToken);
        using var writer = ControlProtocol.Writer(pipe);
        using var reader = ControlProtocol.Reader(pipe);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(replyTimeout ?? ReplyTimeout);
        try
        {
            // A pipe has no buffer to speak of: even the write waits for a session that is not reading.
            await writer.WriteLineAsync(request.ToJsonString().AsMemory(), limit.Token);
            return await ReadReplyAsync(reader, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SessionException($"Session {sessionId} is open, but did not answer within {(replyTimeout ?? ReplyTimeout).TotalSeconds:0.##} seconds.");
        }
    }

    public static async Task<SessionStatus> StatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        var reply = await RequestAsync(sessionId, new JsonObject { ["cmd"] = "status" }, cancellationToken);
        return SessionStatus.FromJson(reply["status"]!.AsObject());
    }

    /// <summary>The live event stream as JSON lines (the same events <c>kc run</c> writes), until the session closes its pipe.</summary>
    public static async IAsyncEnumerable<string> EventsAsync(string sessionId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var pipe = await ConnectAsync(sessionId, cancellationToken);
        using var writer = ControlProtocol.Writer(pipe);
        using var reader = ControlProtocol.Reader(pipe);
        await writer.WriteLineAsync(new JsonObject { ["cmd"] = "events" }.ToJsonString());
        await ReadReplyAsync(reader, cancellationToken);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string sessionId, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName(sessionId), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken);
            return pipe;
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            await pipe.DisposeAsync();
            throw new SessionException($"Session {sessionId} is open, but its control pipe does not answer.");
        }
    }

    private static async Task<JsonObject> ReadReplyAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string line = await reader.ReadLineAsync(cancellationToken) ?? throw new SessionException("The session closed its control pipe without answering.");
        JsonObject? reply;
        try
        {
            reply = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            reply = null;
        }
        if (reply is null)
        {
            throw new SessionException("The session sent an answer that is not a JSON object.");
        }

        if (reply["ok"] is not JsonValue ok || !ok.TryGetValue(out bool accepted) || !accepted)
        {
            throw new SessionException(reply["error"] is JsonValue error && error.TryGetValue(out string? message) ? message : "The session refused the request.");
        }

        return reply;
    }
}
