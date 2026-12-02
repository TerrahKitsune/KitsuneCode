using System.IO.Pipes;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Listens on the session's control pipe while the session is open (see <see cref="ControlProtocol"/>), and acts on
/// it through <see cref="ControlTarget"/>. Disposing it closes the pipe; event followers get what was already
/// emitted, then end of stream.
/// </summary>
public sealed class ControlServer : IDisposable
{
    private const int MaxRequestChars = 1_000_000;

    private const int MaxFollowerBacklog = 10_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _sessionId;
    private readonly ControlTarget _target;
    private readonly EventBroadcaster _events;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private readonly Lock _gate = new();
    private readonly HashSet<PipeStream> _open = [];
    private readonly List<ChannelWriter<string>> _followers = [];
    private readonly List<Task> _followerDone = [];
    private readonly IDisposable _doneWatch;
    private NamedPipeServerStream? _listening;
    private RunDone? _lastDone;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="ControlServer"/> class: opens the pipe (it exists when this returns) and starts answering. Throws <see cref="IOException"/> when it can't be created.</summary>
    public ControlServer(string sessionId, ControlTarget target, EventBroadcaster events)
    {
        _sessionId = sessionId;
        _target = target;
        _events = events;

        // Read once: a request still being answered after Dispose reads this, and the source's Token throws once disposed.
        _stopping = _stop.Token;

        // The broadcaster may outlive this session (a window's sessions share one), so what ended a turn is kept here, per session.
        _doneWatch = events.Subscribe(e =>
        {
            if (e is RunDone done)
            {
                Volatile.Write(ref _lastDone, done);
            }
        });
        _listening = ControlProtocol.CreateServer(sessionId);
        _ = Task.Run(AcceptAsync);
    }

    public void Dispose()
    {
        List<Task> followers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _listening?.Dispose();
            _listening = null;
            foreach (var writer in _followers)
            {
                writer.TryComplete();
            }

            followers = [.. _followerDone];
        }

        // Followers write what was already emitted (the run's last event), and waiters see it, before the pipe ends.
        Task.WhenAll(followers).Wait(DrainTimeout);
        _doneWatch.Dispose();
        _stop.Cancel();
        _stop.Dispose();
        lock (_gate)
        {
            foreach (var stream in _open)
            {
                stream.Dispose();
            }

            _open.Clear();
        }
    }

    /// <summary>
    /// A line of the request, at most <see cref="MaxRequestChars"/> long; null when the client sent more (the connection is dropped: a pipe has no buffer,
    /// and an answer to a client that is still writing would wait for it for ever) or nothing.
    /// </summary>
    private static async Task<string?> ReadLimitedLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var line = new System.Text.StringBuilder();
        var one = new char[1];
        while (await reader.ReadAsync(one.AsMemory(), cancellationToken) == 1)
        {
            if (one[0] == '\n')
            {
                return line.ToString();
            }

            if (line.Length >= MaxRequestChars)
            {
                return null;
            }

            line.Append(one[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }

    private static Task Reply(StreamWriter writer, JsonObject reply) => writer.WriteLineAsync(reply.ToJsonString(Json));

    private async Task AcceptAsync()
    {
        while (true)
        {
            NamedPipeServerStream? server;
            lock (_gate)
            {
                server = _listening;
            }

            if (server is null)
            {
                return;
            }

            try
            {
                await server.WaitForConnectionAsync(_stopping);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (IOException)
            {
                // A client that connected and left at once: listen again.
                if (!Relisten(server, serve: false))
                {
                    return;
                }

                continue;
            }
            if (!Relisten(server, serve: true))
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(server));
        }
    }

    /// <summary>Puts a fresh instance on the pipe so the next client finds it while this one is served.</summary>
    private bool Relisten(NamedPipeServerStream current, bool serve)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                current.Dispose();
                return false;
            }
            if (serve)
            {
                _open.Add(current);
            }
            else
            {
                current.Dispose();
            }

            try
            {
                _listening = ControlProtocol.CreateServer(_sessionId);
            }
            catch (IOException)
            {
                _listening = null;
                return false;
            }
            return true;
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server)
    {
        Action? release = null;
        try
        {
            using var reader = ControlProtocol.Reader(server);
            using var writer = ControlProtocol.Writer(server);
            string? line;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping))
            {
                timeout.CancelAfter(RequestTimeout);
                line = await ReadLimitedLineAsync(reader, timeout.Token);
            }
            if (line is null)
            {
                return;
            }

            JsonObject? request;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                request = null;
            }
            if (request?["cmd"] is not JsonValue commandNode || !commandNode.TryGetValue<string>(out var command))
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
            Action? afterReply = null;
            try
            {
                (reply, afterReply, release) = await HandleAsync(command, request);
            }
            catch (Exception e) when (e is SessionException or Config.ConfigException)
            {
                reply = ControlProtocol.Error(e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                reply = ControlProtocol.Error($"{command} failed: {e.Message}");
            }
            await Reply(writer, reply);
            afterReply?.Invoke();
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally
        {
            // A waiter counts as done only once its reply has been written, or Dispose could close the pipe under it.
            release?.Invoke();
            lock (_gate)
            {
                _open.Remove(server);
            }

            server.Dispose();
        }
    }

    /// <summary>The reply, what to run after it has been written, and what to run when the request is over however it ended.</summary>
    private async Task<(JsonObject Reply, Action? AfterReply, Action? Release)> HandleAsync(string command, JsonObject request)
    {
        if (command == "end")
        {
            // The session ends right after it has answered, so the answer is not lost to a closing pipe.
            var end = _target.PrepareEnd();
            return (ControlProtocol.Ok(new JsonObject { ["result"] = "ending" }), end, null);
        }
        if (command == "wait")
        {
            return await WaitAsync(request, null);
        }

        if (command == "send" && request["wait"]?.GetValue<bool>() == true && request["text"]?.GetValue<string>() is { } text && !string.IsNullOrWhiteSpace(text))
        {
            return await WaitAsync(request, text);
        }

        return (await HandleOtherAsync(command, request), null, null);
    }

    private async Task<JsonObject> HandleOtherAsync(string command, JsonObject request)
    {
        switch (command)
        {
            case "status":
                return ControlProtocol.Ok(new JsonObject { ["status"] = _target.Status().ToJson() });
            case "send":
                if (request["text"]?.GetValue<string>() is not { } text || string.IsNullOrWhiteSpace(text))
                {
                    return ControlProtocol.Error("send needs a non-empty text.");
                }

                return ControlProtocol.Ok(new JsonObject { ["result"] = await _target.SendAsync(text, _stopping) });
            case "cancel":
                string cancelled = await _target.CancelAsync(_stopping);
                return ControlProtocol.Ok(new JsonObject { ["result"] = cancelled, ["ending"] = _target.ExitsOnCancel && cancelled == ControlTarget.Cancelled });
            case "pending":
                return ControlProtocol.Ok(new JsonObject { ["pending"] = PendingJson() });
            case "answer":
                if (request["id"]?.GetValue<string>() is not { } id || request["answer"] is not JsonObject answer)
                {
                    return ControlProtocol.Error("answer needs an id and an answer.");
                }

                _target.Answer(id, answer);
                return ControlProtocol.Ok(new JsonObject { ["id"] = id });
            case ControlTarget.SwitchAgent or ControlTarget.SwitchModel or ControlTarget.SwitchEffort:
                if (request["value"]?.GetValue<string>() is not { Length: > 0 } value)
                {
                    return ControlProtocol.Error($"{command} needs a value.");
                }

                return ControlProtocol.Ok(new JsonObject { ["status"] = (await _target.CommandAsync(command, value, _stopping)).Status.ToJson() });
            case "command":
                if (request["name"]?.GetValue<string>() is not { Length: > 0 } name)
                {
                    return ControlProtocol.Error("command needs a name.");
                }

                var (status, result) = await _target.CommandAsync(name, request["argument"]?.GetValue<string>() ?? string.Empty, _stopping);
                var reply = new JsonObject { ["status"] = status.ToJson(), ["result"] = result.Text };
                if (result.Undone is { } undone)
                {
                    reply["undone"] = new JsonObject { ["prompt"] = undone.Prompt, ["changedFiles"] = new JsonArray([.. undone.ChangedFiles.Select(f => (JsonNode)JsonValue.Create(f)!)]) };
                }

                return ControlProtocol.Ok(reply);
            default:
                return ControlProtocol.Error($"Unknown command {command}.");
        }
    }

    private JsonArray PendingJson() => new([.. _target.Pending().Select(p => (JsonNode)p.ToJson())]);

    /// <summary>
    /// Waits for the turn that is running (or that <paramref name="text"/> starts or joins) to end, or for the session
    /// to ask for input, or for the timeout. A session that is idle when nothing is sent answers at once.
    /// </summary>
    private async Task<(JsonObject Reply, Action? AfterReply, Action? Release)> WaitAsync(JsonObject request, string? text)
    {
        TimeSpan? timeout = request["timeoutMs"] is { } ms ? TimeSpan.FromMilliseconds(ms.GetValue<double>()) : null;
        RunDone? done = null;
        bool queued = false;

        // A message queued after the turn's last step starts the next turn, so a RunDone that arrives while it is still queued is not its turn's.
        using var subscription = _events.Subscribe(e =>
        {
            if (e is RunDone d && !(Volatile.Read(ref queued) && _target.Status().Queued > 0))
            {
                Volatile.Write(ref done, d);
            }
        });
        var follower = new TaskCompletionSource();
        lock (_gate)
        {
            if (_disposed)
            {
                return (ControlProtocol.Error("The session is closing."), null, null);
            }

            _followerDone.Add(follower.Task);
        }
        Action release = () =>
        {
            follower.TrySetResult();
            Untrack(follower.Task);
        };
        try
        {
            string? sent = text is null ? null : await _target.SendAsync(text, _stopping);
            Volatile.Write(ref queued, sent == ControlTarget.Queued);
            bool active = sent is not null || _target.Status().State != SessionStatus.Idle;
            var deadline = timeout is { } t ? DateTime.UtcNow + t : (DateTime?)null;
            bool handedBack = false;
            while (true)
            {
                if (!active)
                {
                    return (Outcome("finished", sent, Volatile.Read(ref _lastDone)), null, release);
                }

                if (Volatile.Read(ref done) is { } finished)
                {
                    return (Outcome("finished", sent, finished), null, release);
                }

                // The turn that would have taken the queued message was cancelled and the message handed back: no turn is coming. A front end that
                // starts the next turn from the queue takes a moment between emptying it and starting, so this has to hold on two polls in a row.
                bool noTurnComing = Volatile.Read(ref queued) && _target.Status() is { State: SessionStatus.Idle, Queued: 0 };
                if (noTurnComing && handedBack)
                {
                    return (Outcome("finished", sent, Volatile.Read(ref _lastDone)), null, release);
                }

                handedBack = noTurnComing;
                if (_target.Pending() is { Count: > 0 })
                {
                    return (Outcome("pending", sent, null), null, release);
                }

                if (deadline is { } at && DateTime.UtcNow >= at)
                {
                    return (Outcome("timeout", sent, null), null, release);
                }

                lock (_gate)
                {
                    if (_disposed)
                    {
                        return (Outcome("finished", sent, Volatile.Read(ref _lastDone)), null, release);
                    }
                }

                await Task.Delay(50);
            }
        }
        catch
        {
            release();
            throw;
        }
    }

    private void Untrack(Task task)
    {
        lock (_gate)
        {
            _followerDone.Remove(task);
        }
    }

    private JsonObject Outcome(string outcome, string? sent, RunDone? done)
    {
        var reply = new JsonObject { ["outcome"] = outcome, ["answer"] = outcome == "finished" && (done is null || done.Finish == "stop") ? _target.LastAnswer() : null };
        if (sent is not null)
        {
            reply["result"] = sent;
        }

        if (done is not null)
        {
            reply["done"] = RunEventJson.ToJson(done);
        }

        if (outcome == "pending")
        {
            reply["pending"] = PendingJson();
        }

        return ControlProtocol.Ok(reply);
    }

    private async Task FollowEventsAsync(StreamReader reader, StreamWriter writer)
    {
        // A follower that reads slower than the session writes loses the oldest events instead of growing the session's memory for good.
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxFollowerBacklog) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var done = new TaskCompletionSource();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _followers.Add(channel.Writer);
            _followerDone.Add(done.Task);
        }
        using var subscription = _events.Subscribe(e => channel.Writer.TryWrite(RunEventJson.ToJson(e).ToJsonString(Json)));
        using var gone = new CancellationTokenSource();
        try
        {
            await Reply(writer, ControlProtocol.Ok(new JsonObject { ["events"] = true }));

            // The client sends nothing more: this ends when it hangs up.
            _ = reader.ReadLineAsync(gone.Token).AsTask().ContinueWith(
                _ =>
                {
                    try
                    {
                        gone.Cancel();
                    }
                    catch (ObjectDisposedException) { }
                },
                TaskScheduler.Default);
            await foreach (var line in channel.Reader.ReadAllAsync(gone.Token))
            {
                await writer.WriteLineAsync(line.AsMemory(), gone.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            channel.Writer.TryComplete();
            done.TrySetResult();
            lock (_gate)
            {
                _followers.Remove(channel.Writer);
                _followerDone.Remove(done.Task);
            }
        }
    }
}
