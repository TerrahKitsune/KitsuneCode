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

    public const int MaxCompactionFailures = 3;

    /// <summary>The usage <see cref="UsageRecord.Purpose"/> of every summary request, so none counts as the conversation's own call.</summary>
    public const string CompactionPurpose = "compaction";

    public const string ContinueMessage = "Context was compacted. Continue with the task where you left off.";

    /// <summary>The share of the context (by size) that compacting a turn in progress must free, or fewer steps are kept.</summary>
    private const double MinFreedShare = 0.2;
    private const string TextOnlyReminder = "Reply with the summary as plain text only. Do not call any tool.";

    private long _contextTokens;
    private long _pendingChars;

    /// <summary>Set when automatic compaction failed <see cref="MaxCompactionFailures"/> times in a row, so it isn't retried on every step.</summary>
    private bool _autoCompactionPaused;
    private int _autoCompactionFailures;

    /// <summary>The message count at which an automatic compaction found nothing to compact; it looks again once the turn has grown.</summary>
    private int _skippedAtMessages = -1;
    private bool _skipNoticed;

    /// <summary>The share of the context window at which compaction starts: agent, else model, else defaults.</summary>
    public double CompactAt => Agent.Config.Compaction.At ?? ModelConfig.CompactAt ?? _services.Config.App.Defaults.CompactAt;

    /// <summary>A rough count of the context the next call sends: the last call's prompt and reply, plus what came since.</summary>
    public long ContextEstimate => _contextTokens + (_pendingChars / 4);

    /// <summary>The context's size to show: the prompt of the last call; after a compaction (or when the last call is not the last message) the estimate, until the next call says.</summary>
    public long ContextTokens => _contextTokens > 0 || LastUsage is null ? LastUsage?.PromptTokens ?? 0 : ContextEstimate;

    private Message? LastCompaction => _messages.LastOrDefault(IsCompaction);

    /// <summary>What <see cref="Context"/> selects from <paramref name="messages"/>, which may be a stored session's: nothing here needs the session to be open.</summary>
    public static IReadOnlyList<Message> ContextOf(IReadOnlyList<Message> messages)
    {
        var marker = messages.LastOrDefault(IsCompaction);
        if (marker is null)
        {
            return [.. messages.Where(m => m.State == MessageState.Complete).Select(WithPrunedOutputs)];
        }

        var compaction = marker.Parts.OfType<CompactionPart>().Single();

        // The turn that was running when the compaction happened keeps its thinking: its tool_use needs it.
        var before = messages.Where(m => m.State == MessageState.Complete && m.Seq < marker.Seq && !IsCompaction(m)).ToList();
        bool midTurn = before.LastOrDefault() is { Role: Role.Assistant } last && last.Parts.OfType<ToolCallPart>().Any();
        int keepThinkingFrom = compaction.PromptSeq is not null ? 0 : midTurn ? before.Where(m => m.Role == Role.User).Select(m => m.Seq).DefaultIfEmpty(0).Max() : marker.Seq;
        var kept = messages.Where(m => m.State == MessageState.Complete && !IsCompaction(m)
            && (m.Seq >= compaction.KeepFromSeq || m.Seq == compaction.PromptSeq));
        return [SummaryMessage(compaction), .. kept.Select(m => m.Seq < keepThinkingFrom ? WithoutSignedReasoning(m) : m).Select(WithPrunedOutputs)];
    }

    /// <summary>
    /// Compacts now (<paramref name="trigger"/>: auto, manual or overflow). Returns false when there is nothing new to
    /// summarize before the kept turns, or the model gave no summary; the history is then left as it is.
    /// </summary>
    public Task<bool> CompactAsync(string trigger, CancellationToken cancellationToken) => CompactAsync(trigger, cancellationToken, null);

    /// <summary>
    /// Compacts now as a run of its own (<c>/compact</c>): it ends with a done event, as a turn does, so whoever waits for the
    /// session sees it end. It finishes as <c>compacted</c>, <c>nothing</c> (the history is left as it is), <c>cancelled</c> or <c>error</c>.
    /// </summary>
    public async Task<RunResult> CompactRunAsync(CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SetWorking(true);
        try
        {
            bool compacted = await CompactAsync("manual", cancellationToken);
            return Done(compacted ? "compacted" : "nothing", ExitCode.Ok, compacted ? 1 : 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Done("cancelled", ExitCode.Cancelled, 0);
        }
        catch (ProviderException e)
        {
            Log.Write($"provider error ({e.Kind})", e);
            _sink.Emit(new RunError(e.Message, false));
            return Done("error", ExitCode.Failure, 1);
        }
        finally
        {
            SetWorking(false);
        }

        RunResult Done(string finish, int exit, int steps)
        {
            var result = new RunResult(finish, exit, new RunTotals(steps, 0, 0, 0, 0, null, watch.ElapsedMilliseconds));
            _sink.Emit(new RunDone(result.Finish, result.ExitCode, result.Totals));
            return result;
        }
    }

    internal static bool IsCompaction(Message m) => m.Parts.Any(p => p is CompactionPart);

    /// <summary>
    /// A kept message from before a compaction, without its signed or redacted (Anthropic) thinking: the rebuilt
    /// history no longer matches what those blocks were produced in, and the API's history check rejects them.
    /// </summary>
    private static Message WithoutSignedReasoning(Message m)
    {
        if (!m.Parts.Any(p => p is ReasoningPart { Signature: not null } or ReasoningPart { Redacted: not null }))
        {
            return m;
        }

        return CopyWithParts(m, m.Parts.Where(p => p is not ReasoningPart { Signature: not null } and not ReasoningPart { Redacted: not null }));
    }

    private static Message SummaryMessage(CompactionPart compaction) => new()
    {
        SessionId = string.Empty, Role = Role.User, AgentHash = string.Empty, Model = new ModelRef(string.Empty, string.Empty, string.Empty), Synthetic = true,
        Parts = { new TextPart { Text = $"This conversation was compacted. Summary of the earlier part:\n\n{compaction.Summary}" } },
    };

    private static long MessageChars(Message m) => m.Parts.Sum(p => p switch
    {
        TextPart t => t.Text.Length,
        ReasoningPart r => r.Text.Length,
        ToolCallPart c => c.Output.Length + (c.RawInput?.Length ?? c.Input.ToString().Length),
        _ => 0,
    });

    /// <summary>Index in <paramref name="context"/> of the first message of the last <paramref name="turns"/> turns (a turn starts at a real user message, not a synthetic note).</summary>
    private static int KeptTurnsStart(IReadOnlyList<Message> context, int turns)
    {
        int seen = 0;
        for (int i = context.Count - 1; i >= 0; i--)
        {
            if (context[i].Role == Role.User && !context[i].Synthetic && context[i].Seq > 0 && ++seen == turns)
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// On resume: a reply that was still streaming when its process died is marked interrupted (kept, not sent again),
    /// and tool calls that never finished get an error result so the history stays well-formed. Nothing is replayed.
    /// </summary>
    private void MarkInterrupted()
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
            if (!changed)
            {
                continue;
            }

            _services.Store.UpdateMessage(message);
            any = true;
        }
        if (any)
        {
            Notify("The last run of this session was interrupted; its partial reply is kept and marked.");
        }
    }

    private void InitContextEstimate()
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

    private void Skip(string trigger, string why)
    {
        if (trigger != "auto")
        {
            Notify(why);
            return;
        }
        _skippedAtMessages = MessageCount;

        // One notice per run; the later ones go to the log.
        if (_skipNoticed)
        {
            Log.Write(why);
        }
        else
        {
            Notify(why);
        }

        _skipNoticed = true;
    }

    /// <summary>
    /// A compaction that failed. An automatic one is tried again at the next step while the context is still over the
    /// threshold; after <see cref="MaxCompactionFailures"/> failures in a row automatic compaction pauses for the rest of the run,
    /// with a notice and an error event.
    /// </summary>
    private void CompactionFailed(string trigger, string why)
    {
        Notify(why);
        if (trigger != "auto" || ++_autoCompactionFailures < MaxCompactionFailures)
        {
            return;
        }

        _autoCompactionPaused = true;
        string stopped = $"Automatic compaction failed {MaxCompactionFailures} times in a row and is paused until the next run; compact by hand with /compact, or the context may overflow.";
        Log.Write(stopped);
        _sink.Emit(new RunError(stopped, false));
        Notify(stopped);
    }

    private async Task CompactIfNeededAsync(Totals totals, CancellationToken cancellationToken)
    {
        if (_autoCompactionPaused || _skippedAtMessages == MessageCount || ContextWindow is not { } window || ContextEstimate < CompactAt * window)
        {
            return;
        }

        try
        {
            await CompactAsync("auto", cancellationToken, totals);
        }
        catch (ProviderException e)
        {
            CompactionFailed("auto", $"Compaction failed: {e.Message}. The history is kept as it is.");
        }
    }

    private async Task<bool> CompactAsync(string trigger, CancellationToken cancellationToken, Totals? totals)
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
        ChatRequest SummaryRequest(string text) => new(
            Model,
            ModelConfig,
            SystemPrompt,
            [
                .. toSummarize, new Message
            {
                SessionId = Id, Role = Role.User, AgentHash = Agent.Snapshot.Hash, Model = Model, Synthetic = true,
                Parts = { new TextPart { Text = text } },
            }
            ],
            _tools.Definitions,
            EffectiveEffort,
            Vision,
            NoToolCalls: true);

        // The tools stay in the request so the prompt prefix (and the server's cache of it) is the same, but none may be called.
        // A model that calls one anyway gets one more try with a short instruction to answer in text.
        string asked = instructions;
        string summary, reasoning;
        CallFinished finished;
        UsageRecord usage;
        CallTimer timer;
        for (int attempt = 1; ; attempt++)
        {
            (summary, reasoning, finished, timer) = await SummarizeAsync(SummaryRequest(asked), cancellationToken);
            usage = UsageOf(finished, timer, Model, purpose: CompactionPurpose);
            totals?.Add(usage);
            _sink.Emit(new UsageReported(usage));
            bool toolCall = finished.Finish == "tool_calls";

            // A summary cut off by the output limit would drop the rest of what it had to keep.
            bool cutOff = finished.Finish == "length";
            if (!toolCall && !cutOff && summary.Length > 0)
            {
                break;
            }

            _services.Store.AddUsage(usage);
            if (toolCall && attempt == 1)
            {
                Log.Write($"compaction ({trigger}): the model called a tool instead of writing the summary; asking again for text only");
                asked = instructions + "\n\n" + TextOnlyReminder;
                continue;
            }
            CompactionFailed(trigger, toolCall ? "Compaction failed: the model called a tool instead of writing the summary, twice. The history is kept as it is." : cutOff ? "Compaction failed: the summary was cut off by the output limit. The history is kept as it is." : "Compaction failed: the model wrote an empty summary. The history is kept as it is.");
            return false;
        }

        var marker = new Message
        {
            SessionId = Id, Role = Role.Assistant, AgentHash = Agent.Snapshot.Hash, Model = Model, Synthetic = true, SubagentId = SubagentId,
            Finish = finished.Finish, CompletedAt = DateTimeOffset.UtcNow,
        };
        if (reasoning.Length > 0)
        {
            marker.Parts.Add(new ReasoningPart { Text = reasoning });
        }

        marker.Parts.Add(new CompactionPart
        {
            Summary = summary, Trigger = trigger, PromptSeq = split.PromptIndex is { } p ? context[p].Seq : null,
            KeepFromSeq = keepFrom < context.Count ? context[keepFrom].Seq : context[^1].Seq + 1,
        });
        _services.Store.AppendMessage(marker);
        var compaction = marker.Parts.OfType<CompactionPart>().Single();
        lock (_streamLock)
        {
            lock (_messagesLock)
            {
                _messages.Add(marker);
            }

            _sink.Emit(new CompactionHappened(trigger, summary, compaction.KeepFromSeq, compaction.PromptSeq) { Stored = StoredOf(marker) });
        }

        _services.Store.AddUsage(UsageOf(finished, timer, Model, marker.Id, CompactionPurpose));
        Log.Write($"compacted ({trigger}): {context.Count} messages → summary of {summary.Length} chars + {context.Count - keepFrom} kept");

        // The state follows the marker at once: the hooks below can be cancelled, and the history is compacted either way.
        // A run that was working (the history ends with a step, not the user's prompt) carries on: the model is told so.
        if (_runInProgress && _messages.LastOrDefault(m => !IsCompaction(m))?.Role == Role.Assistant)
        {
            AddUserMessage(ContinueMessage, synthetic: true, source: "compaction");
        }

        _autoCompactionFailures = 0;
        _autoCompactionPaused = false;
        _skippedAtMessages = -1;
        RefreshEnvironment();
        ResetContextEstimate();

        if (Hooks.Has("PostCompact"))
        {
            var input = ContextHookInput("PostCompact");
            input["trigger"] = trigger;
            input["compact_summary"] = summary;
            await Hooks.RunAsync("PostCompact", input, null, cancellationToken);
        }

        // The session's SessionStart hooks belong to the session; a sub-agent keeps the context it was given.
        if (!IsSubAgent)
        {
            await StartAsync("compact", cancellationToken);
            ResetContextEstimate(); // the hooks may have added context
        }
        return true;
    }

    /// <summary>After a compaction nothing is known of the context's size but its text.</summary>
    private void ResetContextEstimate()
    {
        _contextTokens = 0;
        _pendingChars = SystemPrompt.Length + Context().Sum(MessageChars);
    }

    /// <summary>
    /// Where to cut: when earlier turns can go, the last <c>keepTurns</c> turns are kept whole; otherwise (one long turn is
    /// all there is, or its earlier turns are already summarised) everything but the last <c>keepSteps</c> steps goes into the summary, and the turn's own prompt
    /// is kept verbatim after it. Null when there is nothing new to summarise.
    /// </summary>
    private (int KeepFrom, int? PromptIndex)? FindCompactionSplit(IReadOnlyList<Message> context)
    {
        int? previousStart = LastCompaction?.Parts.OfType<CompactionPart>().Single().KeepFromSeq;
        int turnFrom = KeptTurnsStart(context, Math.Max(1, Agent.Config.Compaction.KeepTurns));
        if (turnFrom <= 0)
        {
            turnFrom = KeptTurnsStart(context, 1);
        }

        // Only worth a model call when the kept turns start later than the last compaction's did.
        if (turnFrom > 0 && (previousStart is null || context[turnFrom].Seq > previousStart))
        {
            return (turnFrom, null);
        }

        int prompt = -1;
        for (int i = context.Count - 1; i >= 0 && prompt < 0; i--)
        {
            if (context[i].Role == Role.User && !context[i].Synthetic && context[i].Seq > 0)
            {
                prompt = i;
            }
        }

        if (prompt < 0)
        {
            return null;
        }

        var steps = Enumerable.Range(prompt + 1, context.Count - prompt - 1).Where(i => context[i].Role == Role.Assistant).ToList();

        // The last KeepSteps steps stay, unless that leaves too little to summarize: a few big tool results can be most of the
        // context, and keeping them whole would free nothing. Then fewer stay, down to the last step.
        int keep = Agent.Config.Compaction.KeepSteps;
        long total = context.Sum(MessageChars);
        int kept = Math.Min(keep, steps.Count);
        for (; kept > 1; kept--)
        {
            long freed = context.Take(steps[steps.Count - kept]).Sum(MessageChars);
            if (freed >= total * MinFreedShare)
            {
                break;
            }
        }
        int keepFrom = kept > 0 ? steps[steps.Count - kept] : prompt + 1;
        int first = LastCompaction is null ? 0 : 1;
        bool somethingNew = Enumerable.Range(first, Math.Max(0, keepFrom - first)).Any(i => i != prompt);
        return somethingNew ? (keepFrom, prompt) : null;
    }

    private async Task<string> CompactionInstructionsAsync(string trigger, CancellationToken cancellationToken)
    {
        if (Hooks.Has("PreCompact"))
        {
            var input = ContextHookInput("PreCompact");
            input["trigger"] = trigger;
            if ((await Hooks.RunAsync("PreCompact", input, null, cancellationToken)).AdditionalContext is { } fromHook)
            {
                return fromHook;
            }
        }
        var compaction = Agent.Config.Compaction;
        if (compaction.PromptFile is { } file)
        {
            string path = KitsunePaths.Expand(file);
            if (!File.Exists(path))
            {
                throw new ConfigException(path, null, $"compaction prompt file of agent '{Agent.Name}' not found");
            }

            return File.ReadAllText(path).Trim();
        }
        return compaction.Prompt ?? DefaultCompactionPrompt;
    }

    private async Task<(string Summary, string Reasoning, CallFinished Finished, CallTimer Timer)> SummarizeAsync(ChatRequest request, CancellationToken cancellationToken, string? provider = null, int? maxAttempts = null)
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
                        case TextChunk t:
                            text.Append(t.Text);
                            break;
                        case ReasoningChunk r:
                            reasoning.Append(r.Text);
                            break;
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
