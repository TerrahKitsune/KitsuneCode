using System.Collections.Concurrent;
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

    // An answered request leaves the pending list when whoever asked takes the answer, a moment after it is given.
    private static readonly TimeSpan AnsweredSettles = TimeSpan.FromSeconds(5);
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
    private readonly IDisposable _stateWatch;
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
        _stateWatch = target.Watch(
            status => events.Emit(new StateChanged(status)),
            info => events.Emit(new PendingOpened(info)),
            id => events.Emit(new PendingAnswered(id)),
            () => QueuedReturned?.Invoke());
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>Queued messages were given back instead of being taken into a turn; a wait for one of them has no turn to wait for.</summary>
    private event Action? QueuedReturned;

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
        }

        // The last thing every follower hears; what the process goes on to do (exit, open another session) is not its concern.
        _stateWatch.Dispose();
        _events.Emit(new SessionClosed());
        lock (_gate)
        {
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

    private static bool Flag(JsonObject request, string name) => request[name] is JsonValue value && value.TryGetValue(out bool set) && set;

    /// <summary>An outcome of pending input can be read from the list of requests, and the <c>pending</c> event is raised just after the request is listed; give it a moment to be on the stream before the stream ends.</summary>
    private static async Task EventsOfInputHeardAsync(JsonObject outcome, ConcurrentDictionary<string, bool> opened)
    {
        if (outcome["pending"] is not JsonArray pending)
        {
            return;
        }

        var ids = pending.Select(p => p!["id"]!.GetValue<string>()).ToList();
        for (int i = 0; i < 50 && ids.Any(id => !opened.ContainsKey(id)); i++)
        {
            await Task.Delay(10);
        }
    }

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
            if (command == "events" || (command is "send" or "command" or "answer" && Flag(request, "events")))
            {
                try
                {
                    await FollowEventsAsync(reader, writer, command, request);
                }
                catch (Exception e) when (e is SessionException or Config.ConfigException)
                {
                    // A refusal comes before the first event, so it is the whole answer.
                    await Reply(writer, ControlProtocol.Error(e.Message));
                }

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
            return await WaitAsync(request, null, CancellationToken.None);
        }

        if (command == "send" && Flag(request, "wait") && request["text"]?.GetValue<string>() is { } text && !string.IsNullOrWhiteSpace(text))
        {
            return await WaitAsync(request, () => SendForWaitAsync(request), CancellationToken.None);
        }

        if (command == "command" && Flag(request, "wait"))
        {
            return await WaitAsync(request, () => StartCommandAsync(request), CancellationToken.None);
        }

        return (await HandleOtherAsync(command, request), null, null);
    }

    private async Task<Delivered> SendForWaitAsync(JsonObject request) => new(await DeliverAsync(request));

    /// <summary>Delivers the message of a <c>send</c> request, with the image files it names (full paths).</summary>
    private async Task<string> DeliverAsync(JsonObject request)
    {
        if (request["text"]?.GetValue<string>() is not { } text || string.IsNullOrWhiteSpace(text))
        {
            throw new SessionException("send needs a non-empty text.");
        }

        var images = request["images"] is JsonArray files ? files.Select(f => f!.GetValue<string>()).ToList() : [];
        return await _target.SendAsync(text, images, _stopping);
    }

    /// <summary>Carries out a command that starts a run, for a request that goes on to wait for or follow the run; any other command is refused before it does anything.</summary>
    private async Task<Delivered> StartCommandAsync(JsonObject request)
    {
        if (request["name"]?.GetValue<string>() is not { Length: > 0 } name)
        {
            throw new SessionException("command needs a name.");
        }

        if (!_target.StartsRun(name))
        {
            throw new SessionException($"{name} does not start a run, so there is nothing to wait for or follow.");
        }

        var (_, result) = await _target.CommandAsync(name, request["argument"]?.GetValue<string>() ?? string.Empty, _stopping);
        return new Delivered(result.Delivery ?? ControlTarget.Started, result.Text);
    }

    /// <summary>
    /// Answers pending input for a request that goes on to follow the turn, and returns once the session no longer lists it: a follow ends where input is
    /// pending, and must not end on the one just answered.
    /// </summary>
    private async Task<Delivered> AnswerForFollowAsync(JsonObject request)
    {
        if (request["id"]?.GetValue<string>() is not { } id || request["answer"] is not JsonObject answer)
        {
            throw new SessionException("answer needs an id and an answer.");
        }

        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _events.Subscribe(e =>
        {
            if (e is PendingAnswered answered && answered.Id == id)
            {
                taken.TrySetResult();
            }
        });
        _target.Answer(id, answer);
        if (_target.Pending().Any(p => p.Id == id))
        {
            try
            {
                await taken.Task.WaitAsync(AnsweredSettles, _stopping);
            }
            catch (TimeoutException)
            {
                // Whoever asked is slow to take the answer: the follow goes on, and may end on this request.
            }
        }

        return new Delivered(ControlTarget.Answered);
    }

    private async Task<JsonObject> HandleOtherAsync(string command, JsonObject request)
    {
        switch (command)
        {
            case "status":
                return ControlProtocol.Ok(new JsonObject { ["status"] = _target.Status().ToJson() });
            case "send":
                return ControlProtocol.Ok(new JsonObject { ["result"] = await DeliverAsync(request) });
            case "mcp":
                return ControlProtocol.Ok(new JsonObject { ["servers"] = new JsonArray([.. _target.McpServers().Select(s => (JsonNode)McpServerJson.ToJson(s))]) });
            case "queue":
                return ControlProtocol.Ok(new JsonObject { ["queued"] = new JsonArray([.. _target.QueuedMessages().Select(q => (JsonNode)q.ToJson())]) });
            case "unqueue":
                if (request["id"]?.GetValue<string>() is not { Length: > 0 } queuedId)
                {
                    return ControlProtocol.Error("unqueue needs the id of a queued message.");
                }

                return ControlProtocol.Ok(new JsonObject { ["removed"] = _target.Unqueue(queuedId).ToJson() });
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
    /// Waits for the turn that is running (or that <paramref name="start"/> starts or joins) to end, or for the session
    /// to ask for input, or for the timeout. A session that is idle when nothing is sent answers at once.
    /// </summary>
    private async Task<(JsonObject Reply, Action? AfterReply, Action? Release)> WaitAsync(JsonObject request, Func<Task<Delivered>>? start, CancellationToken cancellationToken, Action? turnEnded = null)
    {
        TimeSpan? timeout = request["timeoutMs"] is { } ms ? TimeSpan.FromMilliseconds(ms.GetValue<double>()) : null;
        RunDone? done = null;
        bool queued = false;
        bool doneBeforeItsTurn = false;
        bool returned = false;

        // What can end the wait wakes it; the wait then looks at how things stand.
        var wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        using var subscription = _events.Subscribe(e =>
        {
            switch (e)
            {
                // A message queued after the turn's last step starts the next turn, so a RunDone that arrives while it is still queued is not its turn's.
                case RunDone when Volatile.Read(ref queued) && _target.Status().Queued > 0:
                    Volatile.Write(ref doneBeforeItsTurn, true);
                    break;
                case RunDone d:
                    Volatile.Write(ref done, d);
                    turnEnded?.Invoke();
                    break;
                case StateChanged { Status.State: SessionStatus.Running }:
                    Volatile.Write(ref doneBeforeItsTurn, false);
                    break;
                case StateChanged or PendingOpened or PendingAnswered or SessionClosed:
                    break;
                default:
                    return;
            }

            wake.Writer.TryWrite(true);
        });

        // The queue is empty after a message was given back: whatever this wait had queued is not going into a turn.
        void GivenBack()
        {
            if (_target.Status().Queued == 0)
            {
                Volatile.Write(ref returned, true);
                wake.Writer.TryWrite(true);
            }
        }

        QueuedReturned += GivenBack;
        var follower = new TaskCompletionSource();
        lock (_gate)
        {
            if (_disposed)
            {
                QueuedReturned -= GivenBack;
                return (ControlProtocol.Error("The session is closing."), null, null);
            }

            _followerDone.Add(follower.Task);
        }
        Action release = () =>
        {
            QueuedReturned -= GivenBack;
            follower.TrySetResult();
            Untrack(follower.Task);
        };
        try
        {
            var delivered = start is null ? null : await start();
            string? sent = delivered?.Delivery;
            string? result = delivered?.Text ?? sent;
            Volatile.Write(ref queued, sent == ControlTarget.Queued);
            bool active = sent is not null || _target.Status().State != SessionStatus.Idle;
            using var untilDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } t)
            {
                untilDeadline.CancelAfter(t);
            }

            while (true)
            {
                if (!active)
                {
                    return (Outcome("finished", result, Volatile.Read(ref _lastDone)), null, release);
                }

                if (Volatile.Read(ref done) is { } finished)
                {
                    return (Outcome("finished", result, finished), null, release);
                }

                // A wait that began between the run's last event and the session going idle never hears that event, and nothing else is coming.
                if (start is null && _target.Status().State == SessionStatus.Idle)
                {
                    return (Outcome("finished", result, Volatile.Read(ref _lastDone)), null, release);
                }

                // The queued message was given back: no turn is coming for it. An empty queue alone does not say so, since a front end that starts
                // the next turn from the queue empties it a moment before the turn starts.
                if (Volatile.Read(ref queued) && Volatile.Read(ref returned) && _target.Status() is { Queued: 0 } status
                    && (status.State == SessionStatus.Idle || Volatile.Read(ref doneBeforeItsTurn)))
                {
                    return (Outcome("finished", result, Volatile.Read(ref _lastDone)), null, release);
                }

                if (_target.Pending() is { Count: > 0 })
                {
                    return (Outcome("pending", result, null), null, release);
                }

                if (untilDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return (Outcome("timeout", result, null), null, release);
                }

                lock (_gate)
                {
                    if (_disposed)
                    {
                        return (Outcome("finished", result, Volatile.Read(ref _lastDone)), null, release);
                    }
                }

                try
                {
                    await wake.Reader.WaitToReadAsync(untilDeadline.Token);
                    wake.Reader.TryRead(out _);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The deadline has passed: the next round reports it.
                }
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

    private JsonObject Outcome(string outcome, string? result, RunDone? done)
    {
        var reply = new JsonObject { ["outcome"] = outcome, ["answer"] = outcome == "finished" && (done is null || done.Finish == "stop") ? _target.LastAnswer() : null };
        if (result is not null)
        {
            reply["result"] = result;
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

    /// <summary>
    /// Follows the session's events on this connection: after <c>from</c> the events a client is missing, then each one as it happens. With <c>untilDone</c>, or for a
    /// <c>send</c> or <c>command</c> that starts a run, it ends where a wait ends and its last line is the outcome (<see cref="WaitAsync"/>'s reply). The follower is
    /// attached before the message or command is delivered, so nothing of the run is missed, and a refusal is the first and only line.
    /// </summary>
    private async Task FollowEventsAsync(StreamReader reader, StreamWriter writer, string command, JsonObject request)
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

        var opened = new ConcurrentDictionary<string, bool>();
        bool ended = false;
        var catchUp = new List<string>();
        IDisposable? subscription = null;
        Action? release = null;
        using var gone = new CancellationTokenSource();
        try
        {
            void Hear(SessionEvent e)
            {
                // A follow that ends with the turn ends with its done event, not with the state event that comes right after it.
                if (Volatile.Read(ref ended))
                {
                    return;
                }

                if (e is PendingOpened pending)
                {
                    opened[pending.Info.Id] = true;
                }

                channel.Writer.TryWrite(RunEventJson.ToJson(e).ToJsonString(Json));
            }

            if (request["from"]?.GetValue<string>() is { Length: > 0 } from)
            {
                int? last = request["last"] is JsonValue count ? count.GetValue<int>() : null;
                _target.CatchUp(from, last, events => catchUp.AddRange(events.Select(e => RunEventJson.ToJson(e).ToJsonString(Json))), () => subscription = _events.Subscribe(Hear));
            }
            else
            {
                subscription = _events.Subscribe(Hear);
            }

            Task<(JsonObject Reply, Action? AfterReply, Action? Release)>? waiting = null;
            if (command != "events" || Flag(request, "untilDone"))
            {
                var delivered = new TaskCompletionSource();
                Func<Task<Delivered>>? start = command switch
                {
                    "send" => () => SendForWaitAsync(request),
                    "command" => () => StartCommandAsync(request),
                    "answer" => () => AnswerForFollowAsync(request),
                    _ => null,
                };
                Func<Task<Delivered>>? delivery = null;
                if (start is not null)
                {
                    delivery = async () =>
                    {
                        try
                        {
                            var result = await start();
                            delivered.TrySetResult();
                            return result;
                        }
                        catch (Exception e)
                        {
                            delivered.TrySetException(e);
                            throw;
                        }
                    };
                }

                waiting = WaitAsync(request, delivery, gone.Token, () => Volatile.Write(ref ended, true));
                if (delivery is null)
                {
                    delivered.TrySetResult();
                }

                if (await Task.WhenAny(delivered.Task, waiting) == delivered.Task)
                {
                    await delivered.Task;
                }
                else
                {
                    var (early, _, earlyRelease) = await waiting;
                    await Reply(writer, early);
                    earlyRelease?.Invoke();
                    return;
                }
            }

            await Reply(writer, ControlProtocol.Ok(new JsonObject { ["events"] = true }));
            foreach (var line in catchUp)
            {
                await writer.WriteLineAsync(line.AsMemory(), gone.Token);
            }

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
            var pump = Task.Run(async () =>
            {
                await foreach (var line in channel.Reader.ReadAllAsync(gone.Token))
                {
                    await writer.WriteLineAsync(line.AsMemory(), gone.Token);
                }
            });
            if (waiting is null)
            {
                await pump;
                return;
            }

            JsonObject outcome;
            (outcome, _, release) = await waiting;
            await EventsOfInputHeardAsync(outcome, opened);
            channel.Writer.TryComplete();
            await pump;
            await writer.WriteLineAsync(outcome.ToJsonString(Json).AsMemory(), gone.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            release?.Invoke();
            subscription?.Dispose();
            channel.Writer.TryComplete();
            done.TrySetResult();
            lock (_gate)
            {
                _followers.Remove(channel.Writer);
                _followerDone.Remove(done.Task);
            }
        }
    }

    private sealed record Delivered(string Delivery, string? Text = null);
}
