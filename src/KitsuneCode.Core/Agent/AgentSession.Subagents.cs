using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Agent;

/// <summary>What one task of a <c>subagent</c> call came to: its answer, and what went wrong when it did not finish.</summary>
/// <param name="Task">The task's number in the call, from 1.</param>
/// <param name="Finish">How the run ended: <c>stop</c>, <c>limit</c>, <c>context</c>, <c>error</c> or <c>cancelled</c>.</param>
/// <param name="Answer">The last answer the sub-agent wrote, if it wrote one.</param>
/// <param name="Problem">Why it did not finish; null when it did.</param>
public sealed record SubAgentOutcome(int Task, string? Answer, string? Problem);

/// <summary>
/// Sub-agents: a run of the agent loop inside this process for one task of the <c>subagent</c> tool. It has its own context on the
/// session's row (messages tagged with <see cref="SubagentId"/>) and shares the session's MCP servers, files read and "always allow"
/// answers. Its steps and tool calls count in the run that called it.
/// </summary>
public sealed partial class AgentSession
{
    /// <summary>The usage <see cref="UsageRecord.Purpose"/> of every model call a sub-agent makes (compaction included).</summary>
    public const string SubagentPurpose = "subagent";

    /// <summary>How many sub-agent tasks of one call run at a time when the server's slot count is not known: the rest wait their turn.</summary>
    public const int MaxParallelSubAgents = 4;

    /// <summary>The totals and limits of the run in progress, which a sub-agent's counts and limits belong to.</summary>
    Totals? _runTotals;
    RunLimits? _runLimits;
    int _subAgentsRunning;

    void BeginStep(Totals totals, RunLimits limits)
    {
        if (!totals.TryBeginStep(limits.MaxSteps)) throw new LimitReachedException("maxSteps");
        ReportProgress(totals);
    }

    /// <summary>The slot count of the model's server: what it reported, else asked now (a session whose model is fully configured never asked), at most 3 seconds; null when unknown.</summary>
    async Task<int?> AskServerSlotsAsync(CancellationToken cancellationToken)
    {
        if (ServerSlots is { } reported) return reported;
        if (_services.Config.App.Providers[ModelConfig.Provider].Type == ProviderType.Anthropic || _services.Providers.For(ModelConfig.Provider) is not ILoadedModelLookup lookup) return null;
        string alias = Model.Name;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var info = await lookup.LoadedModelAsync(timeout.Token, askSlots: true);
            lock (_loadedModelLock)
                if (_loadedModelFor == alias) _serverSlots = info.Slots;
            return info.Slots;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Write($"could not read the slot count from {ModelConfig.Provider}: {e.Message}");
            return null;
        }
    }

    /// <summary>Tells the session's front end how far this sub-agent has got.</summary>
    void ReportProgress(Totals totals, bool done = false)
    {
        if (_parent is { } parent && SubagentId is { } id) parent._sink.Emit(new SubAgentProgress(id, totals.Steps, totals.ToolCalls, done));
    }

    /// <summary>
    /// Runs every task at once, each as a sub-agent on <paramref name="model"/> (a key of config.json's <c>models</c>) at
    /// <paramref name="effort"/>, and returns when all have finished. A task that fails is an outcome with a problem, not an exception;
    /// cancelling <paramref name="cancellationToken"/> ends them all.
    /// </summary>
    internal async Task<IReadOnlyList<SubAgentOutcome>> RunSubAgentsAsync(string callId, IReadOnlyList<string> prompts, string model, string? effort, CancellationToken cancellationToken)
    {
        var totals = _runTotals ?? new Totals();
        var limits = _runLimits ?? EffectiveLimits(null);
        Interlocked.Increment(ref _subAgentsRunning);
        try
        {
            // A model server with one slot gains nothing from two tasks at once but twice the wait for each.
            int? serverSlots = model == Model.Name ? await AskServerSlotsAsync(cancellationToken) : null;
            using var slots = new SemaphoreSlim(serverSlots is { } known ? Math.Max(1, known) : MaxParallelSubAgents);
            var runs = prompts.Select((prompt, i) =>
            {
                int task = i + 1;
                string id = prompts.Count == 1 ? callId : $"{callId}#{task}";
                return Task.Run(async () =>
                {
                    try { await slots.WaitAsync(cancellationToken); }
                    catch (OperationCanceledException) { return new SubAgentOutcome(task, null, "cancelled"); }
                    try { return await RunSubAgentAsync(task, id, prompt, model, effort, limits, totals, cancellationToken); }
                    finally { slots.Release(); }
                }, CancellationToken.None);
            }).ToArray();
            return await Task.WhenAll(runs);
        }
        finally { Interlocked.Decrement(ref _subAgentsRunning); }
    }

    async Task<SubAgentOutcome> RunSubAgentAsync(int task, string id, string prompt, string model, string? effort, RunLimits limits, Totals totals, CancellationToken cancellationToken)
    {
        var observer = new SubAgentObserver(this, id);
        try
        {
            var sub = new AgentSession(this, id, observer);
            sub.InitSubAgent(this, model, effort);
            var result = await sub.RunSubAsync(prompt, cancellationToken, limits, totals);
            string? problem = result.Finish switch
            {
                "stop" => null,
                "limit" => $"stopped at the run limit {observer.Limit}",
                "context" => "its context filled up and compaction could not make room",
                "cancelled" => "cancelled",
                _ => observer.Error ?? "the run failed",
            };
            return new SubAgentOutcome(task, result.Finish == "stop" ? sub.FinalReply() : sub.LastAnswer(), problem);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Write($"sub-agent {id} failed", e);
            return new SubAgentOutcome(task, null, e.Message);
        }
    }

    async Task<RunResult> RunSubAsync(string prompt, CancellationToken cancellationToken, RunLimits limits, Totals parentTotals)
    {
        _runInProgress = true;
        try { return await RunCoreAsync(prompt, cancellationToken, synthetic: false, limits, null, parentTotals); }
        finally { _runInProgress = false; }
    }

    /// <summary>Sets a sub-agent run up: the parent's agent and hooks on <paramref name="model"/>, with its own tools.</summary>
    void InitSubAgent(AgentSession parent, string model, string? effort)
    {
        var modelConfig = _services.Config.Model(model);
        Agent = parent.Agent;
        ModelConfig = modelConfig;
        Model = new ModelRef(model, modelConfig.Provider, modelConfig.Id);
        ReasoningEffort = effort;
        Hooks = parent.Hooks;
        HookContext = parent.HookContext;
        _tools = _services.Tools(Agent, this);
        if (model == parent.Model.Name) InheritLoadedModel(parent);
        else LookUpLoadedModel(model);
        RefreshEnvironment();
        InitContextEstimate();
    }

    /// <summary>Takes what the parent already learned about the same model from the server (its name, images, context window), instead of asking again.</summary>
    void InheritLoadedModel(AgentSession from)
    {
        lock (from._loadedModelLock)
        lock (_loadedModelLock)
        {
            _loadedModelFor = from._loadedModelFor;
            _loadedModelName = from._loadedModelName;
            _serverVision = from._serverVision;
            _serverContext = from._serverContext;
            _serverSlots = from._serverSlots;
        }
    }

    /// <summary>What a sub-agent's run reports to its parent: notices as they are, how it ended (for the result), and nothing else of its stream.</summary>
    sealed class SubAgentObserver(AgentSession parent, string id) : IRunEventSink
    {
        public string? Limit { get; private set; }
        public string? Error { get; private set; }

        public void Emit(RunEvent e)
        {
            switch (e)
            {
                case LimitHit limit: Limit = limit.Limit; break;
                case RunError { Retryable: false } error: Error = error.Message; break;
                case Notice notice: parent._sink.Emit(new Notice($"Sub-agent {id}: {notice.Message}")); break;
            }
        }
    }

    /// <summary>While sub-agents run, an MCP server's elicitation is one of theirs and nobody can answer it: it is declined.</summary>
    sealed class SubAgentElicitation(IElicitationHandler inner, Func<bool> subAgentsRunning) : IElicitationHandler
    {
        public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken) =>
            subAgentsRunning() ? ValueTask.FromResult(new ElicitResult { Action = "decline" }) : inner.ElicitAsync(server, request, cancellationToken);
    }
}
