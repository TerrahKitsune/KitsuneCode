using System.IO.Pipes;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Listens on the session's control pipe while the session is open (see <see cref="ControlProtocol"/>), and acts on
/// it through <see cref="ControlTarget"/>. Disposing it closes the pipe; event followers get what was already
/// emitted, then end of stream.
/// </summary>
public sealed class ControlServer : IDisposable
{
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);
    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly string _sessionId;
    readonly ControlTarget _target;
    readonly EventBroadcaster _events;
    readonly CancellationTokenSource _stop = new();
    readonly Lock _gate = new();
    readonly HashSet<PipeStream> _open = [];
    readonly List<ChannelWriter<string>> _followers = [];
    readonly List<Task> _followerDone = [];
    NamedPipeServerStream? _listening;
    bool _disposed;

    /// <summary>Opens the pipe (it exists when this returns) and starts answering. Throws <see cref="IOException"/> when it can't be created.</summary>
    public ControlServer(string sessionId, ControlTarget target, EventBroadcaster events)
    {
        _sessionId = sessionId;
        _target = target;
        _events = events;
        _listening = ControlProtocol.CreateServer(sessionId);
        _ = Task.Run(AcceptAsync);
    }

    async Task AcceptAsync()
    {
        while (true)
        {
            NamedPipeServerStream? server;
            lock (_gate) server = _listening;
            if (server is null) return;
            try { await server.WaitForConnectionAsync(_stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (IOException)
            {
                // A client that connected and left at once: listen again.
                if (!Relisten(server, serve: false)) return;
                continue;
            }
            if (!Relisten(server, serve: true)) return;
            _ = Task.Run(() => ServeAsync(server));
        }
    }

    /// <summary>Puts a fresh instance on the pipe so the next client finds it while this one is served.</summary>
    bool Relisten(NamedPipeServerStream current, bool serve)
    {
        lock (_gate)
        {
            if (_disposed) { current.Dispose(); return false; }
            if (serve) _open.Add(current); else current.Dispose();
            try { _listening = ControlProtocol.CreateServer(_sessionId); }
            catch (IOException) { _listening = null; return false; }
            return true;
        }
    }

    async Task ServeAsync(NamedPipeServerStream server)
    {
        try
        {
            using var reader = ControlProtocol.Reader(server);
            using var writer = ControlProtocol.Writer(server);
            string? line;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                timeout.CancelAfter(RequestTimeout);
                line = await reader.ReadLineAsync(timeout.Token);
            }
            if (line is null) return;
            JsonObject? request;
            try { request = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { request = null; }
            if (request?["cmd"]?.GetValue<string>() is not { } command)
            {
                await Reply(writer, ControlProtocol.Error("The request is not a JSON object with a cmd."));
                return;
            }
            if (command == "events")
            {
                await FollowEventsAsync(reader, writer);
                return;
            }
            JsonObject reply;
            try { reply = await HandleAsync(command, request); }
            catch (SessionException e) { reply = ControlProtocol.Error(e.Message); }
            catch (Exception e) when (e is not OperationCanceledException) { reply = ControlProtocol.Error($"{command} failed: {e.Message}"); }
            await Reply(writer, reply);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally
        {
            lock (_gate) _open.Remove(server);
            server.Dispose();
        }
    }

    async Task<JsonObject> HandleAsync(string command, JsonObject request)
    {
        switch (command)
        {
            case "status":
                return ControlProtocol.Ok(new JsonObject { ["status"] = _target.Status().ToJson() });
            case "send":
                if (request["text"]?.GetValue<string>() is not { } text || string.IsNullOrWhiteSpace(text))
                    return ControlProtocol.Error("send needs a non-empty text.");
                return ControlProtocol.Ok(new JsonObject { ["result"] = await _target.SendAsync(text, _stop.Token) });
            case "cancel":
                return ControlProtocol.Ok(new JsonObject { ["result"] = await _target.CancelAsync(_stop.Token) });
            default:
                return ControlProtocol.Error($"Unknown command {command}.");
        }
    }

    static Task Reply(StreamWriter writer, JsonObject reply) => writer.WriteLineAsync(reply.ToJsonString(Json));

    async Task FollowEventsAsync(StreamReader reader, StreamWriter writer)
    {
        var channel = Channel.CreateUnbounded<string>();
        var done = new TaskCompletionSource();
        lock (_gate)
        {
            if (_disposed) return;
            _followers.Add(channel.Writer);
            _followerDone.Add(done.Task);
        }
        using var subscription = _events.Subscribe(e => channel.Writer.TryWrite(RunEventJson.ToJson(e).ToJsonString(Json)));
        using var gone = new CancellationTokenSource();
        try
        {
            await Reply(writer, ControlProtocol.Ok(new JsonObject { ["events"] = true }));
            // The client sends nothing more: this ends when it hangs up.
            _ = reader.ReadLineAsync(gone.Token).AsTask().ContinueWith(_ =>
            {
                try { gone.Cancel(); } catch (ObjectDisposedException) { }
            }, TaskScheduler.Default);
            await foreach (var line in channel.Reader.ReadAllAsync(gone.Token)) await writer.WriteLineAsync(line.AsMemory(), gone.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            channel.Writer.TryComplete();
            done.TrySetResult();
        }
    }

    public void Dispose()
    {
        List<Task> followers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _listening?.Dispose();
            _listening = null;
            foreach (var writer in _followers) writer.TryComplete();
            followers = [.. _followerDone];
        }
        _stop.Cancel();
        // Followers write what was already emitted (the run's last event), then end.
        Task.WhenAll(followers).Wait(DrainTimeout);
        lock (_gate)
        {
            foreach (var stream in _open) stream.Dispose();
            _open.Clear();
        }
    }
}
