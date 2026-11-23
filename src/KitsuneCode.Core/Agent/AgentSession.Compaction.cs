using System.Text;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// Compaction: when the context fills up, the model sees the system prompt, a summary of the earlier conversation and
/// the last turns verbatim. Nothing is deleted; a marker message records the summary and where the kept turns start.
/// </summary>
public sealed partial class AgentSession
{
    public const string DefaultCompactionPrompt = """
        Your context is full, so the conversation so far will be replaced by your summary of it. Write that summary
        for yourself, to carry on the work without the earlier messages. Keep:
        - the user's goal and every instruction or preference they gave;
        - decisions made and why;
        - files, paths and commands that matter, and what was changed;
        - what was tried and what happened, including errors;
        - where things stand now and the next steps.
        Be concise and factual, in plain bullet points. Don't call any tools; reply with the summary only.
        """;

    long _contextTokens;
    long _pendingChars;

    Message? LastCompaction => _messages.LastOrDefault(IsCompaction);

    /// <summary>
    /// On resume: a reply that was still streaming when its process died is marked interrupted (kept, not sent again),
    /// and tool calls that never finished get an error result so the history stays well-formed. Nothing is replayed.
    /// </summary>
    void MarkInterrupted()
    {
        bool any = false;
        foreach (var message in _messages)
        {
            bool changed = false;
            if (message.State == MessageState.Streaming)
            {
                message.State = MessageState.Interrupted;
                message.Error ??= "Interrupted: KitsuneCode stopped during this reply.";
                changed = true;
            }
            foreach (var call in message.ToolCalls.Where(c => c.Status == ToolStatus.Running))
            {
                call.Status = ToolStatus.Error;
                call.Output = "Interrupted: KitsuneCode stopped before this tool call finished.";
                changed = true;
            }
            if (!changed) continue;
            _services.Store.UpdateMessage(message);
            any = true;
        }
        if (any) Notify("The last run of this session was interrupted; its partial reply is kept and marked.");
    }

    static bool IsCompaction(Message m) => m.Parts.Any(p => p is CompactionPart);

    /// <summary>
    /// A kept message from before a compaction, without its signed or redacted (Anthropic) thinking: the rebuilt
    /// history no longer matches what those blocks were produced in, and the API's history check rejects them.
    /// </summary>
    static Message WithoutSignedReasoning(Message m)
    {
        if (!m.Parts.Any(p => p is ReasoningPart { Signature: not null } or ReasoningPart { Redacted: not null })) return m;
        return new Message
        {
            Id = m.Id, SessionId = m.SessionId, Seq = m.Seq, Role = m.Role, AgentHash = m.AgentHash, Model = m.Model,
            CreatedAt = m.CreatedAt, CompletedAt = m.CompletedAt, State = m.State, Synthetic = m.Synthetic, Finish = m.Finish, Error = m.Error,
            Parts = [.. m.Parts.Where(p => p is not ReasoningPart { Signature: not null } and not ReasoningPart { Redacted: not null })],
        };
    }

    static Message SummaryMessage(CompactionPart compaction) => new()
    {
        SessionId = "", Role = Role.User, AgentHash = "", Model = new ModelRef("", "", ""), Synthetic = true,
        Parts = { new TextPart { Text = $"This conversation was compacted. Summary of the earlier part:\n\n{compaction.Summary}" } },
    };

    /// <summary>The share of the context window at which compaction starts: agent, else model, else defaults.</summary>
    public double CompactAt => Agent.Config.Compaction.At ?? ModelConfig.CompactAt ?? _services.Config.App.Defaults.CompactAt;

    /// <summary>A rough count of the context the next call sends: the last call's prompt and reply, plus what came since.</summary>
    public long ContextEstimate => _contextTokens + _pendingChars / 4;

    void InitContextEstimate()
    {
        var last = _messages.LastOrDefault(m => m.State == MessageState.Complete);
        if (LastUsage is { } usage && last is not null && !IsCompaction(last) && usage.MessageId == last.Id)
        {
            _contextTokens = usage.PromptTokens + usage.OutputTokens;
            _pendingChars = 0;
        }
        else
        {
            _contextTokens = 0;
            _pendingChars = SystemPrompt.Length + Context().Sum(MessageChars);
        }
    }

    static long MessageChars(Message m) => m.Parts.Sum(p => p switch
    {
        TextPart t => t.Text.Length,
        ReasoningPart r => r.Text.Length,
        ToolCallPart c => c.Output.Length + (c.RawInput?.Length ?? c.Input.ToString().Length),
        _ => 0,
    });

    /// <summary>Set when automatic compaction can't help in this run (nothing to compact, or it failed <see cref="MaxCompactionFailures"/> times in a row), so it isn't retried on every step.</summary>
    bool _autoCompactionPaused;
    int _autoCompactionFailures;

    public const int MaxCompactionFailures = 3;

    /// <summary>The usage <see cref="UsageRecord.Purpose"/> of a summary request that did not produce the summary.</summary>
    public const string CompactionPurpose = "compaction";
    const string TextOnlyReminder = "Reply with the summary as plain text only. Do not call any tool.";

    void Skip(string trigger, string why)
    {
        if (trigger == "auto") _autoCompactionPaused = true;
        Notify(why);
    }

    /// <summary>
    /// A compaction that failed. An automatic one is tried again at the next step while the context is still over the
    /// threshold; after <see cref="MaxCompactionFailures"/> failures in a row automatic compaction pauses for the rest of the run,
    /// with a notice and an error event.
    /// </summary>
    void CompactionFailed(string trigger, string why)
    {
        Notify(why);
        if (trigger != "auto" || ++_autoCompactionFailures < MaxCompactionFailures) return;
        _autoCompactionPaused = true;
        string stopped = $"Automatic compaction failed {MaxCompactionFailures} times in a row and is paused until the next run; compact by hand with /compact, or the context may overflow.";
        Log.Write(stopped);
        _sink.Emit(new RunError(stopped, false));
        Notify(stopped);
    }

    async Task CompactIfNeededAsync(Totals totals, CancellationToken cancellationToken)
    {
        if (_autoCompactionPaused || ContextWindow is not { } window || ContextEstimate < CompactAt * window) return;
        try { await CompactAsync("auto", cancellationToken, totals); }
        catch (ProviderException e) { CompactionFailed("auto", $"Compaction failed: {e.Message}. The history is kept as it is."); }
    }

    /// <summary>
    /// Compacts now (<paramref name="trigger"/>: auto, manual or overflow). Returns false when there is nothing new to
    /// summarize before the kept turns, or the model gave no summary; the history is then left as it is.
    /// </summary>
    public Task<bool> CompactAsync(string trigger, CancellationToken cancellationToken) => CompactAsync(trigger, cancellationToken, null);

    async Task<bool> CompactAsync(string trigger, CancellationToken cancellationToken, Totals? totals)
    {
        // Summarise: whole turns when between turns, else everything but the last steps of the turn.
        var context = Context();
        if (FindCompactionSplit(context) is not { } split)
        {
            Skip(trigger, "Nothing to compact yet: even the last steps of the turn in progress are all there is, or everything older is already summarized.");
            return false;
        }
        int keepFrom = split.KeepFrom;

        string instructions = await CompactionInstructionsAsync(trigger, cancellationToken);
        var toSummarize = context.Take(keepFrom).ToList();
        ChatRequest SummaryRequest(string text) => new(Model, ModelConfig, SystemPrompt,
            [.. toSummarize, new Message
            {
                SessionId = Id, Role = Role.User, AgentHash = Agent.Snapshot.Hash, Model = Model, Synthetic = true,
                Parts = { new TextPart { Text = text } },
            }], _tools.Definitions, EffectiveEffort, Vision, NoToolCalls: true);

        // The tools stay in the request so the prompt prefix (and the server's cache of it) is the same, but none may be called.
        // A model that calls one anyway gets one more try with a short instruction to answer in text.
        string asked = instructions;
        string summary, reasoning;
        CallFinished finished;
        UsageRecord usage;
        for (int attempt = 1; ; attempt++)
        {
            CallTimer timer;
            (summary, reasoning, finished, timer) = await SummarizeAsync(SummaryRequest(asked), cancellationToken);
            usage = new UsageRecord
            {
                SessionId = Id, Model = Model, AgentHash = Agent.Snapshot.Hash, Purpose = CompactionPurpose,
                PromptTokens = finished.Usage.Prompt, CachedTokens = finished.Usage.Cached, OutputTokens = finished.Usage.Output,
                ReasoningTokens = finished.Usage.Reasoning, CacheWriteTokens = finished.Usage.CacheWrite, Finish = finished.Finish,
                DurationMs = timer.ElapsedMs, TimeToFirstTokenMs = timer.FirstTokenMs, Timings = finished.Usage.Timings,
            };
            totals?.Add(usage);
            _sink.Emit(new UsageReported(usage));
            bool toolCall = finished.Finish == "tool_calls";
            if (!toolCall && summary.Length > 0) break;
            _services.Store.AddUsage(usage);
            if (toolCall && attempt == 1)
            {
                Log.Write($"compaction ({trigger}): the model called a tool instead of writing the summary; asking again for text only");
                asked = instructions + "\n\n" + TextOnlyReminder;
                continue;
            }
            CompactionFailed(trigger, toolCall
                ? "Compaction failed: the model called a tool instead of writing the summary, twice. The history is kept as it is."
                : "Compaction failed: the model wrote an empty summary. The history is kept as it is.");
            return false;
        }

        var marker = new Message
        {
            SessionId = Id, Role = Role.Assistant, AgentHash = Agent.Snapshot.Hash, Model = Model, Synthetic = true,
            Finish = finished.Finish, CompletedAt = DateTimeOffset.UtcNow,
        };
        if (reasoning.Length > 0) marker.Parts.Add(new ReasoningPart { Text = reasoning });
        marker.Parts.Add(new CompactionPart
        {
            Summary = summary, Trigger = trigger, PromptSeq = split.PromptIndex is { } p ? context[p].Seq : null,
            KeepFromSeq = keepFrom < context.Count ? context[keepFrom].Seq : context[^1].Seq + 1,
        });
        _services.Store.AppendMessage(marker);
        lock (_messagesLock) _messages.Add(marker);
        _services.Store.AddUsage(new UsageRecord
        {
            SessionId = usage.SessionId, MessageId = marker.Id, Model = usage.Model, AgentHash = usage.AgentHash,
            PromptTokens = usage.PromptTokens, CachedTokens = usage.CachedTokens, OutputTokens = usage.OutputTokens,
            ReasoningTokens = usage.ReasoningTokens, CacheWriteTokens = usage.CacheWriteTokens, Finish = usage.Finish,
            DurationMs = usage.DurationMs, TimeToFirstTokenMs = usage.TimeToFirstTokenMs, Timings = usage.Timings,
        });
        Log.Write($"compacted ({trigger}): {context.Count} messages → summary of {summary.Length} chars + {context.Count - keepFrom} kept");
        _sink.Emit(new CompactionHappened(trigger, summary));

        if (Hooks.Has("PostCompact"))
        {
            var input = ContextHookInput("PostCompact");
            input["trigger"] = trigger;
            input["compact_summary"] = summary;
            await Hooks.RunAsync("PostCompact", input, null, cancellationToken);
        }
        // 3. A run that was working (the history ends with a step, not the user's prompt) carries on: the model is told so.
        if (_runInProgress && _messages.LastOrDefault(m => !IsCompaction(m))?.Role == Role.Assistant) AddUserMessage(ContinueMessage, synthetic: true, source: "compaction");
        _autoCompactionFailures = 0;
        _autoCompactionPaused = false;
        RefreshEnvironment();
        await StartAsync("compact", cancellationToken);
        _contextTokens = 0;
        _pendingChars = SystemPrompt.Length + Context().Sum(MessageChars);
        return true;
    }

    public const string ContinueMessage = "Context was compacted. Continue with the task where you left off.";

    /// <summary>
    /// Where to cut: when earlier turns can go, the last <c>keepTurns</c> turns are kept whole; otherwise (one long turn is
    /// all there is, or its earlier turns are already summarised) everything but the last <c>keepSteps</c> steps goes into the summary, and the turn's own prompt
    /// is kept verbatim after it. Null when there is nothing new to summarise.
    /// </summary>
    (int KeepFrom, int? PromptIndex)? FindCompactionSplit(IReadOnlyList<Message> context)
    {
        int? previousStart = LastCompaction?.Parts.OfType<CompactionPart>().Single().KeepFromSeq;
        int turnFrom = KeptTurnsStart(context, Math.Max(1, Agent.Config.Compaction.KeepTurns));
        if (turnFrom <= 0) turnFrom = KeptTurnsStart(context, 1);
        // Only worth a model call when the kept turns start later than the last compaction's did.
        if (turnFrom > 0 && (previousStart is null || context[turnFrom].Seq > previousStart)) return (turnFrom, null);

        int prompt = -1;
        for (int i = context.Count - 1; i >= 0 && prompt < 0; i--)
            if (context[i].Role == Role.User && !context[i].Synthetic && context[i].Seq > 0) prompt = i;
        if (prompt < 0) return null;
        var steps = Enumerable.Range(prompt + 1, context.Count - prompt - 1).Where(i => context[i].Role == Role.Assistant).ToList();
        int keep = Math.Max(1, Agent.Config.Compaction.KeepSteps);
        int keepFrom = steps.Count > keep ? steps[^keep] : prompt + 1;
        int first = LastCompaction is null ? 0 : 1;
        bool somethingNew = Enumerable.Range(first, Math.Max(0, keepFrom - first)).Any(i => i != prompt);
        return somethingNew ? (keepFrom, prompt) : null;
    }

    /// <summary>Index in <paramref name="context"/> of the first message of the last <paramref name="turns"/> turns (a turn starts at a real user message, not a synthetic note).</summary>
    static int KeptTurnsStart(IReadOnlyList<Message> context, int turns)
    {
        int seen = 0;
        for (int i = context.Count - 1; i >= 0; i--)
            if (context[i].Role == Role.User && !context[i].Synthetic && context[i].Seq > 0 && ++seen == turns) return i;
        return 0;
    }

    async Task<string> CompactionInstructionsAsync(string trigger, CancellationToken cancellationToken)
    {
        if (Hooks.Has("PreCompact"))
        {
            var input = ContextHookInput("PreCompact");
            input["trigger"] = trigger;
            if ((await Hooks.RunAsync("PreCompact", input, null, cancellationToken)).AdditionalContext is { } fromHook) return fromHook;
        }
        var compaction = Agent.Config.Compaction;
        if (compaction.PromptFile is { } file)
        {
            string path = KitsunePaths.Expand(file);
            if (!File.Exists(path)) throw new ConfigException(path, null, $"compaction prompt file of agent '{Agent.Name}' not found");
            return File.ReadAllText(path).Trim();
        }
        return compaction.Prompt ?? DefaultCompactionPrompt;
    }

    async Task<(string Summary, string Reasoning, CallFinished Finished, CallTimer Timer)> SummarizeAsync(ChatRequest request, CancellationToken cancellationToken, string? provider = null, int? maxAttempts = null)
    {
        int attempts = Math.Max(1, maxAttempts ?? _services.Config.App.Retries);
        for (int attempt = 1; ; attempt++)
        {
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            var timer = new CallTimer();
            try
            {
                await foreach (var e in _services.Providers.For(provider ?? Model.Provider).StreamAsync(request, cancellationToken))
                {
                    timer.Token();
                    switch (e)
                    {
                        case TextChunk t: text.Append(t.Text); break;
                        case ReasoningChunk r: reasoning.Append(r.Text); break;
                        case CallFinished f: return (text.ToString().Trim(), reasoning.ToString(), f, timer);
                    }
                }
                throw new ProviderException(ProviderErrorKind.StreamDropped, "The stream ended without a finish reason.");
            }
            catch (ProviderException e) when (e.Retryable && attempt < attempts)
            {
                _sink.Emit(new RunError($"Retrying (summary {attempt + 1}/{attempts})… {e.Message}", true));
                await _services.Delay(e.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)), cancellationToken);
            }
        }
    }
}
