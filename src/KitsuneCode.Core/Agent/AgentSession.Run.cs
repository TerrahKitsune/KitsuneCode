using System.Diagnostics;
using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Agent;

/// <content>The agent loop: a run from its prompt to its end, with the model calls and the tool calls in it.</content>
public sealed partial class AgentSession
{
    /// <summary>How many Stop-hook continues in a row (with no tool call in between) a run allows.</summary>
    public const int MaxStopContinues = 5;

    /// <summary>True while a run is going (a prompt, a continue or a sub-agent task): a compaction then is mid-turn and the model is told to carry on.</summary>
    private bool _runInProgress;

    private bool _dropQueuedAtNextRun;

    /// <summary>The reply that is streaming now; null between model calls.</summary>
    private volatile StreamSpeed? _streaming;

    /// <summary>
    /// How fast the model writes: of the reply that is streaming once it has run a moment, else of the last finished
    /// model call. Null when neither gives a figure.
    /// </summary>
    public OutputSpeed? Speed => _streaming?.At(Stopwatch.GetTimestamp()) ?? OutputSpeed.Of(LastUsage);

    // ---- the loop

    /// <summary>
    /// Runs one turn: the prompt, then model calls and tool calls until the model stops, a limit is hit, the run is
    /// cancelled or the provider fails. <paramref name="limits"/> overrides the agent's own limits field by field.
    /// </summary>
    public async Task<RunResult> RunAsync(string prompt, CancellationToken cancellationToken, bool synthetic = false, RunLimits? limits = null, IReadOnlyList<ToolImage>? images = null, string? source = null)
    {
        _runInProgress = true;
        SetWorking(true);
        try
        {
            return await RunCoreAsync(prompt, cancellationToken, synthetic, limits, images, null, source);
        }
        finally
        {
            _runInProgress = false;
            _runTotals = null;
            _runLimits = null;
            SetWorking(false);
        }
    }

    /// <summary>
    /// Runs the loop on the history as it is, adding no message (<c>/continue</c>): for a turn that stopped (a dropped
    /// connection, a crash) while the model still owed a reply. See <see cref="CanContinue"/>.
    /// </summary>
    public Task<RunResult> ContinueAsync(CancellationToken cancellationToken) => ContinueAsync(cancellationToken, null);

    /// <summary><see cref="ContinueAsync(CancellationToken)"/> with <paramref name="limits"/> overriding the agent's own, as for <see cref="RunAsync"/>.</summary>
    public async Task<RunResult> ContinueAsync(CancellationToken cancellationToken, RunLimits? limits)
    {
        _runInProgress = true;
        SetWorking(true);
        try
        {
            return await RunCoreAsync(null, cancellationToken, false, limits, null, null);
        }
        finally
        {
            _runInProgress = false;
            _runTotals = null;
            _runLimits = null;
            SetWorking(false);
        }
    }

    /// <summary>A null <paramref name="prompt"/> continues the history as it is (<see cref="ContinueAsync(CancellationToken)"/>).</summary>
    private async Task<RunResult> RunCoreAsync(string? prompt, CancellationToken cancellationToken, bool synthetic, RunLimits? limits, IReadOnlyList<ToolImage>? images, Totals? parentTotals, string? source = null)
    {
        await LoadedModelLookup;
        if (IsSingle)
        {
            await FollowServerAsync();
        }

        var watch = Stopwatch.StartNew();
        var totals = new Totals(parentTotals);
        var effective = EffectiveLimits(limits);
        _runTotals = totals;
        _runLimits = effective;
        using var wallClock = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (effective.MaxWallTime is { } maxWallTime)
        {
            wallClock.CancelAfter(maxWallTime);
        }

        var token = wallClock.Token;
        string finish = "stop";
        int stopContinues = 0;
        bool askedAgainAfterRepeats = false;
        bool promptStored = false;
        if (FolderMissing)
        {
            _sink.Emit(new RunError($"The session's folder {WorkingFolder} no longer exists. Move the session to another folder before running it (kc sessions move {Id} <folder>).", false));
            return Done("error", ExitCode.Failure);
        }
        if (IsSingle && ModelConfig.IsOffline)
        {
            Log.Write($"{ModelConfig.Provider} is offline; nothing was sent");
            _sink.Emit(new RunError(OfflineMessage(), false));
            return Done("error", ExitCode.Failure, ProviderErrorKind.Connection);
        }
        if (_toolsBuiltFor != Model.Name)
        {
            BuildTools();
        }

        _autoCompactionPaused = false;
        _autoCompactionFailures = 0;
        _skippedAtMessages = -1;
        _skipNoticed = false;

        // Messages a cancelled turn never reached, and nobody took back (a front end that returns them to its input does so first), are not
        // this turn's: they would arrive after its prompt as the newest instruction.
        if (_dropQueuedAtNextRun)
        {
            _dropQueuedAtNextRun = false;
            if (UnqueueAll() is { Count: > 0 } stale)
            {
                Notify($"{stale.Count} queued message{(stale.Count == 1 ? string.Empty : "s")} from the cancelled run {(stale.Count == 1 ? "was" : "were")} not sent.");
            }
        }

        _queue.Open();

        try
        {
            await _hooks.StartedAsync(token);

            await _tools.PrepareAsync(token);
            if (!synthetic)
            {
                _outputLimitRetries = 0;
            }

            if (prompt is not null)
            {
                AddUserMessage(prompt, synthetic, images, source);
                promptStored = true;
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                AddQueuedMessages();
                BeginStep(totals, effective);
                await CompactIfNeededAsync(totals, token);
                Message reply;
                try
                {
                    reply = await CallModelAsync(totals, token);
                }
                catch (ProviderException e) when (e.Kind == ProviderErrorKind.ContextOverflow)
                {
                    Log.Write("context overflow; compacting and retrying once", e);
                    if (!await CompactOnOverflowAsync(totals, token))
                    {
                        throw new ContextFullException(e.Message);
                    }

                    BeginStep(totals, effective);
                    try
                    {
                        reply = await CallModelAsync(totals, token);
                    }
                    catch (ProviderException again) when (again.Kind == ProviderErrorKind.ContextOverflow)
                    {
                        throw new ContextFullException(again.Message);
                    }
                }
                catch (RepeatingReplyException e) when (!askedAgainAfterRepeats)
                {
                    // The stopped reply is marked incomplete, so the model is not sent its own loop to carry on from.
                    askedAgainAfterRepeats = true;
                    Log.Write("the reply repeated itself; asking again once: " + e.Message);
                    Notify($"{e.Message} Asking the model again.");
                    AddUserMessage(RepeatingReplyException.Note, synthetic: true, source: "repeat");
                    continue;
                }
                askedAgainAfterRepeats = false;
                finish = reply.Finish ?? "stop";
                if (finish == "length" && !reply.ToolCalls.Any() && FilledContextWindow())
                {
                    // Cut off by the window, not by the output limit: the same as an overflow, compact and carry on.
                    Log.Write("the reply was cut off by the context window; compacting");
                    if (!await CompactOnOverflowAsync(totals, token))
                    {
                        throw new ContextFullException("The reply was cut off because the context window is full.");
                    }

                    continue;
                }
                if (finish == "length" && !reply.ToolCalls.Any() && TryRetryAfterOutputLimit(reply))
                {
                    continue;
                }

                if (reply.ToolCalls.Any())
                {
                    stopContinues = 0;
                    await RunToolsAsync(reply, totals, effective.MaxToolCalls, token);
                    if (ReviewAnswered)
                    {
                        // The answer ends a review: no model call follows it.
                        finish = "stop";
                        break;
                    }

                    continue;
                }
                if (HasQueued)
                {
                    // The user sent something while the reply streamed: it is the next thing to answer.
                    stopContinues = 0;
                    continue;
                }
                if (await StopHookAsync(reply, stopContinues > 0, token) is not { } next)
                {
                    if (CloseQueueIfEmpty())
                    {
                        break;
                    }

                    stopContinues = 0;
                    continue;
                }
                if (++stopContinues > MaxStopContinues)
                {
                    Notify($"A Stop hook asked to continue {MaxStopContinues} times in a row without a tool call; the run ends here.");
                    break;
                }
                AddUserMessage(next, synthetic: true, source: "stop hook");
            }
            StartTitleGeneration(finish);
            return Done(finish, ExitCode.Ok);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Done("cancelled", ExitCode.Cancelled);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Limit("maxWallTime");
        }
        catch (LimitReachedException e)
        {
            return Limit(e.Limit);
        }
        catch (RepeatingReplyException e)
        {
            Notify($"{e.Message} It did so again after being told; the run ends here.");
            return Limit("textRepeatLimit");
        }
        catch (ContextFullException e)
        {
            Log.Write("context full: " + e.Message);
            _sink.Emit(new RunError($"The context is full and compaction can't make room: {e.Message}", false));
            return Done("context", ExitCode.Context);
        }
        catch (ProviderException e)
        {
            Log.Write($"provider error ({e.Kind})", e);
            _sink.Emit(new RunError(e.Message, false));
            return Done("error", ExitCode.Failure, e.Kind);
        }
        catch (Exception e)
        {
            Log.Write("run failed", e);
            _sink.Emit(new RunError($"The run failed: {e.Message}", false));
            return Done("error", ExitCode.Failure);
        }

        RunResult Limit(string limit)
        {
            Log.Write($"run limit {limit} reached");
            _sink.Emit(new LimitHit(limit));
            return Done("limit", ExitCode.Limit);
        }

        RunResult Done(string reason, int exit, ProviderErrorKind? errorKind = null)
        {
            ReportProgress(totals, done: true);
            if (!_goalLoopActive)
            {
                _queue.Close();
            }

            if (prompt is not null && !promptStored && !synthetic)
            {
                _unstoredPrompt = prompt;
            }

            if (reason == "cancelled")
            {
                _dropQueuedAtNextRun = true;
            }

            var result = new RunResult(reason, exit, totals.ToEvent(watch.ElapsedMilliseconds), errorKind);
            EmitDone(result);
            return result;
        }
    }

    /// <summary>Compacts for an overflow; a summary request that overflows too ends the run as <c>context</c>, like an overflow nothing can fix.</summary>
    private async Task<bool> CompactOnOverflowAsync(Totals totals, CancellationToken cancellationToken)
    {
        try
        {
            return await CompactAsync("overflow", cancellationToken, totals);
        }
        catch (ProviderException e) when (e.Kind == ProviderErrorKind.ContextOverflow)
        {
            throw new ContextFullException(e.Message);
        }
    }

    /// <summary>Adds the queued messages to the conversation, in order, as ordinary user messages.</summary>
    private void AddQueuedMessages()
    {
        foreach (var queued in UnqueueAll())
        {
            AddUserMessage(queued.Text, synthetic: false, queued.Images);
            _sink.Emit(new QueuedMessageSent(queued.Text));
        }
    }

    /// <summary>The reference events of <paramref name="message"/> carry once the message is stored.</summary>
    private StoredMessage StoredOf(Message message) => StoredMessage.Of(message, Agent.Name);

    private void AddUserMessage(string text, bool synthetic, IReadOnlyList<ToolImage>? images = null, string? source = null)
    {
        if (string.IsNullOrEmpty(Info.Title) && !synthetic && !IsSubAgent)
        {
            Info.Title = TitleFrom(text);
            _services.Store.UpdateSession(Info);
            RaiseChanged();
        }
        var message = new Message
        {
            SessionId = Id, Role = Role.User, AgentHash = Agent.Snapshot.Hash, Model = Model, Synthetic = synthetic, Source = source, SubagentId = SubagentId,
            CompletedAt = DateTimeOffset.UtcNow, Parts = { new TextPart { Text = text } },
        };
        foreach (var image in images ?? [])
        {
            message.Parts.Add(new ImagePart { Image = image });
        }

        _services.Store.AppendMessage(message);

        // Joining the history and being announced are one step for a follower that is catching up, as a reply's pieces are.
        lock (_streamLock)
        {
            lock (_messagesLock)
            {
                _messages.Add(message);
            }

            _sink.Emit(new UserMessage(text, [.. images ?? []], synthetic, source) { Stored = StoredOf(message) });
        }

        _pendingChars += text.Length;
        if (!synthetic)
        {
            _unstoredPrompt = null;
        }
    }

    /// <summary>The Stop hooks are the session's, run once for its own turn: a sub-agent's reply does not run them.</summary>
    private async Task<string?> StopHookAsync(Message reply, bool active, CancellationToken cancellationToken) =>
        IsSubAgent ? null : await _hooks.StopAsync(reply, active, cancellationToken);

    private async Task<Message> CallModelAsync(Totals totals, CancellationToken cancellationToken)
    {
        int attempts = Math.Max(1, _services.Config.App.Retries);
        for (int attempt = 1; ; attempt++)
        {
            var reply = new StreamingReply(this);
            var speed = new StreamSpeed();
            try
            {
                var request = new ChatRequest(Model, ModelConfig, SystemPrompt, Context(), _tools.Definitions, EffectiveEffort, Vision);
                var provider = _services.Providers.For(Model.Provider);
                var timer = new CallTimer();
                _streaming = speed;
                await foreach (var e in provider.StreamAsync(request, cancellationToken))
                {
                    if (e is CallFinished finished)
                    {
                        var message = reply.Finish(finished.Finish);
                        RecordUsage(message, finished, timer, totals);
                        return message;
                    }
                    timer.Token();
                    if (e is ReasoningChunk or TextChunk or ToolCallBegun or ToolCallArguments)
                    {
                        speed.Count(Stopwatch.GetTimestamp());
                    }

                    reply.Apply(e);
                }
                throw new ProviderException(ProviderErrorKind.StreamDropped, "The stream ended without a finish reason.");
            }
            catch (ProviderException e) when (e.Retryable && attempt < attempts)
            {
                reply.Abandon(MessageState.Incomplete, e.Message);
                Log.Write($"attempt {attempt}/{attempts} failed ({e.Kind})", e);
                _sink.Emit(new RunError($"Retrying ({attempt + 1}/{attempts})… {e.Message}", true));
                await _services.Delay(e.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken);
            }
            catch (ProviderException e)
            {
                reply.Abandon(MessageState.Incomplete, e.Message);
                throw;
            }
            catch (OperationCanceledException)
            {
                reply.Abandon(MessageState.Incomplete, "cancelled");
                throw;
            }
            catch (Exception e)
            {
                reply.Abandon(MessageState.Incomplete, e.Message);
                throw;
            }
            finally
            {
                _streaming = null;
            }
        }
    }

    /// <summary>The usage record of one model call; <paramref name="purpose"/> is empty for the conversation's own calls.</summary>
    private UsageRecord UsageOf(CallFinished finished, CallTimer timer, ModelRef model, string? messageId = null, string purpose = "")
    {
        var u = finished.Usage;
        return new UsageRecord
        {
            SessionId = Id, MessageId = messageId, Model = model, AgentHash = Agent.Snapshot.Hash, Purpose = IsSubAgent ? SubagentPurpose : purpose,
            PromptTokens = u.Prompt, CachedTokens = u.Cached, OutputTokens = u.Output, ReasoningTokens = u.Reasoning,
            CacheWriteTokens = u.CacheWrite, Finish = finished.Finish, DurationMs = timer.ElapsedMs,
            TimeToFirstTokenMs = timer.FirstTokenMs, Timings = u.Timings,
        };
    }

    private void RecordUsage(Message message, CallFinished finished, CallTimer timer, Totals totals)
    {
        var usage = UsageOf(finished, timer, Model, message.Id);
        _services.Store.AddUsage(usage);
        LastUsage = usage;

        // A server that reports no usage says nothing of the context's size: the estimate goes on from the text, the reply included.
        if (usage.PromptTokens == 0)
        {
            _pendingChars += MessageChars(message);
        }
        else
        {
            _contextTokens = usage.PromptTokens + usage.OutputTokens;
            _pendingChars = 0;
        }

        totals.Add(usage);
        _sink.Emit(new UsageReported(usage));
    }

    private async Task RunToolsAsync(Message reply, Totals totals, int? maxToolCalls, CancellationToken cancellationToken)
    {
        var calls = reply.ToolCalls.ToList();
        for (int i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!totals.TryBeginToolCall(maxToolCalls))
                {
                    throw new LimitReachedException("maxToolCalls");
                }

                ReportProgress(totals);
                lock (_streamLock)
                {
                    call.StartedAt = DateTimeOffset.UtcNow;
                    _sink.Emit(new ToolStarted(call.CallId, call.Tool, call.Input) { Stored = StoredOf(reply) });
                }

                var watch = Stopwatch.StartNew();
                var result = await RunToolAsync(call, cancellationToken);
                Finish(call, result, watch.ElapsedMilliseconds);
            }
            catch (Exception e)
            {
                // Every call of the reply needs a result, or the next request is malformed.
                string why = e is LimitReachedException limit ? $"the run limit {limit.Limit} was reached" : e is OperationCanceledException ? "the run was stopped" : $"it failed: {e.Message}";

                // A call that already has its result (storing it is what failed) keeps it; a store that keeps failing must not stop the rest being finished in memory.
                foreach (var unfinished in calls.Skip(i).Where(c => c.Status == ToolStatus.Running))
                {
                    try
                    {
                        Finish(unfinished, ToolResult.Error($"Not completed: {why}."), unfinished.StartedAt is { } at ? (long)(DateTimeOffset.UtcNow - at).TotalMilliseconds : 0);
                    }
                    catch (Exception finishing)
                    {
                        Log.Write($"could not store the result of {unfinished.Tool}", finishing);
                    }
                }
                throw;
            }
        }

        void Finish(ToolCallPart call, ToolResult result, long ms)
        {
            call.Ms = ms;
            call.Output = result.Output;
            _pendingChars += result.Output.Length;
            call.Truncated = result.Truncated;
            call.FullOutputPath = result.FullOutputPath;
            call.Images = [.. result.Images];
            var status = result.Denied ? ToolStatus.Denied : result.IsError ? ToolStatus.Error : ToolStatus.Ok;
            lock (_streamLock)
            {
                call.Status = status;
                _services.Store.UpdateMessage(reply);
                if (call.StartedAt is not null)
                {
                    var finished = new ToolFinished(call.CallId, call.Tool, status.ToString().ToLowerInvariant(), call.Output, call.Truncated, ms)
                    {
                        Images = call.Images,
                        Stored = StoredOf(reply),
                    };
                    _sink.Emit(finished);
                }
            }
        }
    }

    private async Task<ToolResult> RunToolAsync(ToolCallPart call, CancellationToken cancellationToken)
    {
        if (call.RawInput is not null)
        {
            return ToolResult.Error($"The arguments for {call.Tool} were not valid JSON: {call.RawInput}");
        }

        if (await _hooks.BeforeToolAsync(call, cancellationToken) is { } denied)
        {
            call.HookChanged = true;
            return denied;
        }
        var context = new ToolContext { SessionId = Id, WorkingFolder = WorkingFolder, SessionLogDir = LogDir, ScratchDir = ScratchDir, CallId = call.CallId };
        ToolResult result;
        try
        {
            result = await _tools.RunAsync(call.Tool, call.Input, context, cancellationToken);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // A timeout or cancellation inside the tool, not the run's: the model gets an error result and the run goes on.
            Log.Write($"tool {call.Tool} was cancelled from within", e);
            result = ToolResult.Error($"{call.Tool} was cancelled before it finished.");
        }
        catch (Exception e) when (e is not (OperationCanceledException or LimitReachedException))
        {
            Log.Write($"tool {call.Tool} threw", e);
            result = ToolResult.Error($"{call.Tool} failed: {e.Message}");
        }
        return await _hooks.AfterToolAsync(call, result, cancellationToken);
    }

    private RunLimits EffectiveLimits(RunLimits? overrides) => new()
    {
        MaxWallTime = overrides?.MaxWallTime ?? Agent.Config.Limits.MaxWallTime,
        MaxToolCalls = overrides?.MaxToolCalls ?? Agent.Config.Limits.MaxToolCalls,
        MaxSteps = overrides?.MaxSteps ?? Agent.Config.Limits.MaxSteps,
    };

    /// <summary>Whether the last reply used up the context window: prompt and output together reach it.</summary>
    private bool FilledContextWindow() => ContextWindow is { } window && LastUsage is { } u && u.PromptTokens + u.OutputTokens >= window * 0.99;

    /// <summary>The context is full and compacting didn't help (or was already tried): the run ends with finish <c>context</c>.</summary>
    private sealed class ContextFullException(string message) : Exception(message);

    /// <summary>A reply was stopped while it streamed: it ended with the same passage over and over.</summary>
    private sealed class RepeatingReplyException(int passage, int repeats)
        : Exception($"The reply was stopped: it said the same {passage} characters at least {repeats} times in a row.")
    {
        /// <summary>What the model is told before it is asked again.</summary>
        public const string Note = "Your last reply was stopped because it repeated the same passage over and over. Do not repeat it. Carry on with the task from where you were.";
    }

    /// <summary>Builds the assistant message of one call from streamed provider events, saving it as it grows.</summary>
    private sealed class StreamingReply(AgentSession session)
    {
        private const int RepeatCheckEvery = 256;
        private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
        private readonly Dictionary<int, (ToolCallPart Part, StringBuilder Args)> _calls = [];
        private Message? _message;
        private DateTime _lastFlush = DateTime.UtcNow;
        private int _uncheckedChars;

        private Message Current
        {
            get
            {
                if (_message is not null)
                {
                    return _message;
                }

                _message = new Message
                {
                    SessionId = session.Id, Role = Role.Assistant, AgentHash = session.Agent.Snapshot.Hash,
                    Model = session.Model, State = MessageState.Streaming, SubagentId = session.SubagentId,
                };
                session._services.Store.AppendMessage(_message);
                lock (session._messagesLock)
                {
                    session._messages.Add(_message);
                }

                return _message;
            }
        }

        public void Apply(ProviderEvent e)
        {
            var parts = Current.Parts;
            switch (e)
            {
                case ReasoningChunk r:
                    lock (session._streamLock)
                    {
                        if (parts.LastOrDefault() is ReasoningPart { Signature: null, Redacted: null } open)
                        {
                            open.Text += r.Text;
                        }
                        else
                        {
                            parts.Add(new ReasoningPart { Text = r.Text });
                        }

                        session._sink.Emit(new ReasoningDelta(r.Text) { Stored = session.StoredOf(Current) });
                    }

                    break;
                case ReasoningSigned s:
                    lock (session._streamLock)
                    {
                        if (parts.LastOrDefault() is ReasoningPart { Signature: null, Redacted: null } signed)
                        {
                            signed.Signature = s.Signature;
                        }
                        else
                        {
                            parts.Add(new ReasoningPart { Signature = s.Signature });
                        }
                    }

                    break;
                case ReasoningRedacted redacted:
                    lock (session._streamLock)
                    {
                        parts.Add(new ReasoningPart { Redacted = redacted.Data });
                    }

                    break;
                case TextChunk t:
                    lock (session._streamLock)
                    {
                        if (parts.LastOrDefault() is TextPart text)
                        {
                            text.Text += t.Text;
                        }
                        else
                        {
                            parts.Add(new TextPart { Text = t.Text });
                        }

                        session._sink.Emit(new TextDelta(t.Text) { Stored = session.StoredOf(Current) });
                    }

                    break;
                case ToolCallBegun b:
                    lock (session._streamLock)
                    {
                        var call = new ToolCallPart { CallId = b.CallId, Tool = b.Name };
                        parts.Add(call);
                        _calls[b.Index] = (call, new StringBuilder());
                    }

                    break;
                case ToolCallArguments a:
                    if (_calls.TryGetValue(a.Index, out var pending))
                    {
                        pending.Args.Append(a.Fragment);
                    }

                    break;
            }
            if (DateTime.UtcNow - _lastFlush > FlushInterval)
            {
                session._services.Store.UpdateMessage(Current);
                _lastFlush = DateTime.UtcNow;
            }

            StopIfRepeating(e);
        }

        public Message Finish(string finish)
        {
            var message = Current;
            foreach (var (call, args) in _calls.Values)
            {
                string text = args.Length == 0 ? "{}" : args.ToString();
                try
                {
                    call.Input = JsonSerializer.Deserialize<JsonElement>(text);
                }
                catch (JsonException)
                {
                    call.RawInput = text;
                }
            }
            message.Finish = finish;
            message.State = MessageState.Complete;
            message.CompletedAt = DateTimeOffset.UtcNow;
            session._services.Store.UpdateMessage(message);
            return message;
        }

        public void Abandon(MessageState state, string error)
        {
            if (_message is null)
            {
                return;
            }

            _message.State = state;
            _message.Error = error;
            _message.CompletedAt = DateTimeOffset.UtcNow;
            foreach (var (call, _) in _calls.Values)
                if (call.Status == ToolStatus.Running)
                {
                    call.Status = ToolStatus.Error;
                }

            session._services.Store.UpdateMessage(_message);
        }

        /// <summary>Ends the call when the reasoning or the answer that just grew ends with the same passage over and over.</summary>
        private void StopIfRepeating(ProviderEvent e)
        {
            int limit = session.Agent.Config.TextRepeatLimit;
            int added = e switch
            {
                ReasoningChunk r => r.Text.Length,
                TextChunk t => t.Text.Length,
                _ => 0,
            };
            if (limit <= 0 || added == 0)
            {
                return;
            }

            _uncheckedChars += added;
            if (_uncheckedChars < RepeatCheckEvery)
            {
                return;
            }

            _uncheckedChars = 0;
            string grown = Current.Parts[^1] switch
            {
                ReasoningPart reasoning => reasoning.Text,
                TextPart text => text.Text,
                _ => string.Empty,
            };

            // One repeat is not a loop: a reply may quote itself once.
            int repeats = Math.Max(2, limit);
            int passage = RepeatedTail.PassageLength(grown, repeats);
            if (passage > 0)
            {
                throw new RepeatingReplyException(passage, repeats);
            }
        }
    }

    /// <summary>The steps and tool calls of a run and its tokens. A sub-agent run also counts its steps and tool calls in its parent's totals, so the parent's limits cover them.</summary>
    private sealed class Totals(Totals? parent = null)
    {
        public int Steps;
        public int ToolCalls;
        private readonly object _gate = new();

        private long _prompt;
        private long _cached;
        private long _output;
        private long _reasoning;
        private bool _hasReasoning;

        /// <summary>Counts a step, in the parent first, which decides; false (nothing counted) when <paramref name="max"/> is reached.</summary>
        public bool TryBeginStep(int? max)
        {
            if (parent is not null && !parent.TryBeginStep(max))
            {
                return false;
            }

            lock (_gate)
            {
                if (parent is null && Steps >= max)
                {
                    return false;
                }

                Steps++;
                return true;
            }
        }

        public bool TryBeginToolCall(int? max)
        {
            if (parent is not null && !parent.TryBeginToolCall(max))
            {
                return false;
            }

            lock (_gate)
            {
                if (parent is null && ToolCalls >= max)
                {
                    return false;
                }

                ToolCalls++;
                return true;
            }
        }

        public void Add(UsageRecord u)
        {
            _prompt += u.PromptTokens;
            _cached += u.CachedTokens;
            _output += u.OutputTokens;
            if (u.ReasoningTokens is { } r)
            {
                _reasoning += r;
                _hasReasoning = true;
            }
        }

        public RunTotals ToEvent(long ms) => new(Steps, ToolCalls, _prompt, _cached, _output, _hasReasoning ? _reasoning : null, ms);
    }
}
