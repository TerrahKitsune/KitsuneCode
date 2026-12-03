using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>Talks to a live session's control pipe (see <see cref="ControlProtocol"/>).</summary>
public static class ControlClient
{
    /// <summary>How long a session may take to answer a request that doesn't wait for anything: a suspended kc must not hang the command.</summary>
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    // Every event line starts with its type.
    private static readonly string ClosedEvent = "{\"type\":\"" + EventType.Closed.Wire() + "\"";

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
        using var reader = ControlProtocol.Reader(pipe);
        await SendOnlyAsync(pipe, new JsonObject { ["cmd"] = "events" }, cancellationToken);
        await ReadReplyAsync(reader, cancellationToken);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    /// <summary>
    /// Sends a request that is answered with a stream of events (<c>events</c>, or <c>send</c> and <c>command</c> with <c>events</c>), hands each event line to
    /// <paramref name="onLine"/> and returns the outcome the session closes the stream with, or null when the stream ended without one (a plain follow). A refusal is
    /// a <see cref="SessionException"/> before any line, and so is a stream that ends with neither an outcome nor a closed event.
    /// </summary>
    public static async Task<JsonObject?> FollowAsync(string sessionId, JsonObject request, Func<string, Task> onLine, CancellationToken cancellationToken)
    {
        await using var pipe = await ConnectAsync(sessionId, cancellationToken);
        using var reader = ControlProtocol.Reader(pipe);
        await SendOnlyAsync(pipe, request, cancellationToken);
        await ReadReplyAsync(reader, cancellationToken);
        bool closed = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            // An event always starts with its type; the outcome is the one line that starts with ok.
            if (line.StartsWith("{\"ok\":", StringComparison.Ordinal))
            {
                return JsonNode.Parse(line) as JsonObject;
            }

            closed = line.StartsWith(ClosedEvent, StringComparison.Ordinal);
            await onLine(line);
        }

        // A session that stops hosting says so with its last event. Without it the process was killed or crashed.
        if (!closed)
        {
            throw new SessionException($"The process of session {sessionId} went away: the stream ended without a closed event.");
        }

        return null;
    }

    /// <summary>Writes the request of a stream and lets go of the writer at once: the session ends the stream by closing its end, and a writer that is flushed then finds the pipe broken.</summary>
    private static async Task SendOnlyAsync(Stream pipe, JsonObject request, CancellationToken cancellationToken)
    {
        using var writer = ControlProtocol.Writer(pipe);
        await writer.WriteLineAsync(request.ToJsonString().AsMemory(), cancellationToken);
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
