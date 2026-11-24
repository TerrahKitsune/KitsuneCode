using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>Talks to a live session's control pipe (see <see cref="ControlProtocol"/>).</summary>
public static class ControlClient
{
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    static async Task<NamedPipeClientStream> ConnectAsync(string sessionId, CancellationToken cancellationToken)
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

    static async Task<JsonObject> ReadReplyAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string line = await reader.ReadLineAsync(cancellationToken) ?? throw new SessionException("The session closed its control pipe without answering.");
        JsonObject? reply;
        try { reply = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { reply = null; }
        if (reply is null) throw new SessionException("The session sent an answer that is not a JSON object.");
        if (reply["ok"] is not JsonValue ok || !ok.TryGetValue(out bool accepted) || !accepted)
            throw new SessionException(reply["error"] is JsonValue error && error.TryGetValue(out string? message) ? message : "The session refused the request.");
        return reply;
    }

    /// <summary>Sends one request and returns the reply; a refusal is a <see cref="SessionException"/>.</summary>
    public static async Task<JsonObject> RequestAsync(string sessionId, JsonObject request, CancellationToken cancellationToken)
    {
        await using var pipe = await ConnectAsync(sessionId, cancellationToken);
        using var writer = ControlProtocol.Writer(pipe);
        using var reader = ControlProtocol.Reader(pipe);
        await writer.WriteLineAsync(request.ToJsonString());
        return await ReadReplyAsync(reader, cancellationToken);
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
        while (await reader.ReadLineAsync(cancellationToken) is { } line) yield return line;
    }
}
