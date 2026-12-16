using System.Text;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Agent;

/// <content>
/// One live session: its agent, model and conversation, and the agent loop. Every message is saved as it goes, so a
/// killed run leaves its record.
/// </content>
public sealed partial class AgentSession : IDisposable
{
    private static readonly TimeSpan LoadedModelWait = TimeSpan.FromSeconds(5);

    private readonly SessionServices _services;
    private readonly IRunEventSink _sink;
    private readonly List<Message> _messages;

    /// <summary>Guards the list itself (add, remove, clear, and the readers on other threads), not the messages in it.</summary>
    private readonly object _messagesLock = new();

    /// <summary>Held while a reply's text or reasoning is changed and announced, and by <see cref="CatchUp"/>.</summary>
    private readonly Lock _streamLock = new();

    /// <summary>The session whose <c>subagent</c> call this run is; null for a session.</summary>
    private readonly AgentSession? _parent;

    private readonly MessageQueue _queue;
    private readonly SessionHooks _hooks;

    private readonly LoadedModel _loaded = new();

    private readonly object _environmentLock = new();

    private ToolBox _tools = null!;

    private SessionLock? _lock;

    private bool _disposed;

    private bool _working;

    /// <summary>
    /// The name of the <c>single</c> model the user last saw, as its server reported it (or as the session was saved with): a swap is told
    /// against it. Null while kc has no answer for the name it was given, so the first answer is no swap.
    /// </summary>
    private string? _announcedModel;

    private string? _toolsBuiltFor;

    private AgentSession(SessionServices services, SessionInfo info, IRunEventSink sink, List<Message> messages)
    {
        _services = services;
        _sink = sink;
        _queue = new MessageQueue(RaiseChanged, RaiseQueuedReturned);
        _hooks = new SessionHooks(this);
        Info = info;
        _messages = messages;
        _schedule = new SessionSchedule(services.Time, info.Schedule);
        Permissions = new SessionPermissions();
        Log = new FileLog(Path.Combine(services.Config.Paths.SessionLogDir(info.Id), "session.log"));
        FilesRead = new FileReadTracker((path, stamp) => services.Store.SaveFileRead(info.Id, path, stamp));
        if (services.ChildLauncher is { } launcher)
        {
            Children = new Sessions.ChildSessions(info.Id, () => WorkingFolder, new Control.SessionControl(services.Config.Paths, services.Store), services.Store, launcher, services.Config.Paths);
        }

        LastUsage = services.Store.Usage(info.Id).LastOrDefault(u => u.Purpose.Length == 0);

        // The session waits in its subagent or review call while sub-agents or a reviewer run, so any elicitation then comes from one of
        // theirs: nobody can answer it.
        Elicitation = new SubAgentElicitation(services.Elicitation, () => SubAgentsRunning > 0);
        var signIn = services.McpSignIn is { } window ? new SubAgentSignIn(window, () => SubAgentsRunning > 0) : null;
        Mcp = new McpServers(services.Config.Mcp, () => WorkingFolder, Elicitation, Log, services.Config.Paths.McpCacheDir, services.Config.Paths.SessionScratchDir(info.Id), services.Config.Paths.OAuthDir, signIn)
        {
            Notice = Notify,
            Changed = RaiseChanged,
        };
    }

    /// <summary>Initializes a new instance of the <see cref="AgentSession"/> class for a sub-agent run of <paramref name="parent"/>: its own messages and loop on the parent's session row, files, MCP servers and permission answers. No lock, no claim; it ends with its run.</summary>
    private AgentSession(AgentSession parent, string subagentId, IRunEventSink sink)
    {
        _services = parent._services;
        _sink = sink;
        _queue = new MessageQueue(RaiseChanged, RaiseQueuedReturned);
        _hooks = new SessionHooks(this);
        Info = parent.Info;
        _messages = [];
        _schedule = parent._schedule;
        Permissions = new SessionPermissions(parent.Permissions);
        Log = parent.Log;
        FilesRead = parent.FilesRead;
        Mcp = parent.Mcp;
        Elicitation = parent.Elicitation;
        SubagentId = subagentId;
        _parent = parent;
    }

    /// <summary>Raised when something the status shows changed: agent, model, reasoning effort, title, folder, the tools on offer, running or idle. May be raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised when queued messages were given back to whoever sent them (taken back for editing, or removed by id) instead of being taken into a
    /// turn: no turn is coming for them. May be raised on any thread.
    /// </summary>
    public event Action? QueuedReturned;

    public SessionInfo Info { get; }
    public string Id => Info.Id;
    public string WorkingFolder => Info.Folder;

    /// <summary>A session whose folder is gone can be read but not run until it is moved.</summary>
    public bool FolderMissing => !Directory.Exists(WorkingFolder);
    public AgentProfile Agent { get; private set; } = null!;
    public ModelRef Model { get; private set; } = null!;
    public ModelConfig ModelConfig { get; private set; } = null!;
    public string? ReasoningEffort { get; private set; }
    public FileLog Log { get; }
    public string LogDir => _services.Config.Paths.SessionLogDir(Id);

    /// <summary>The session's scratchpad (a sub-agent has its spawner's, as it shares the session).</summary>
    public string ScratchDir => _services.Config.Paths.SessionScratchDir(Id);
    public IReadOnlyList<Message> Messages => _messages;

    public int MessageCount
    {
        get
        {
            lock (_messagesLock)
            {
                return _messages.Count;
            }
        }
    }

    /// <summary>The id of the session's last stored message; null when it has none.</summary>
    public string? LastMessageId
    {
        get
        {
            lock (_messagesLock)
            {
                return _messages.LastOrDefault()?.Id;
            }
        }
    }

    /// <summary>The <see cref="Message.Seq"/> of the session's last stored message; 0 when it has none.</summary>
    public int LastSeq
    {
        get
        {
            lock (_messagesLock)
            {
                return _messages.LastOrDefault()?.Seq ?? 0;
            }
        }
    }

    /// <summary>True while a turn or a compaction run is going; a front end's own idea of running may lag it by a moment.</summary>
    public bool Working => Volatile.Read(ref _working);

    public IReadOnlyList<ToolDefinition> OfferedTools => _tools.Definitions;

    /// <summary>Every tool the session holds for its agent, offered or not (not the agent's commands).</summary>
    public IEnumerable<ITool> AvailableTools => _tools.Available;
    public UsageRecord? LastUsage { get; private set; }

    /// <summary>"Always allow" answers and the repeat guard, for the life of this session. A sub-agent has its own repeat guard and also honours its parent's answers.</summary>
    public SessionPermissions Permissions { get; }

    /// <summary>The files the model has read or written, kept with the session so a resume counts them as read.</summary>
    public FileReadTracker FilesRead { get; }

    /// <summary>Set while the session runs as a child of another (<c>kc run --parent</c>): the environment block names the parent, and the session tools are not offered.</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>The children this session has started with the session tools; null when no launcher is wired (tests, library use).</summary>
    public Sessions.ChildSessions? Children { get; }
    public McpServers Mcp { get; }

    /// <summary>Set on a sub-agent run: the tool call id of the parent's <c>subagent</c> call, plus <c>#index</c> when it ran several tasks. Null for a session.</summary>
    public string? SubagentId { get; }

    public bool IsSubAgent => SubagentId is not null;

    /// <summary>What SessionStart hooks added; sent after the system prompt.</summary>
    public string? HookContext => _hooks.Context;

    /// <summary>
    /// The effort sent with the next call: the session's choice, else the agent's, else the model's. On a <c>single</c> provider's model the
    /// levels are the server's, so only a level picked in the session is sent; without one the server's default applies.
    /// </summary>
    public string? EffectiveEffort => IsSingle ? ReasoningEffort : ReasoningEffort ?? Agent.Config.ReasoningEffort ?? ModelConfig.ReasoningEffort;

    /// <summary>Whether the model owes a reply: what it sees ends with a user message or with tool results, not with an answer.</summary>
    public bool CanContinue => Context().LastOrDefault() is { } last && (last.Role == Role.User || last.ToolCalls.Any());

    public bool HasQueued => _queue.Count > 0;

    public int QueuedCount => _queue.Count;

    /// <summary>
    /// Asks the llama.cpp server which model it has loaded, in the background, once per model chosen in the session;
    /// the environment block is rebuilt when the answer arrives. A model with a configured name needs no answer. A
    /// failed lookup leaves no name and isn't retried until the model changes.
    /// </summary>
    public Task LoadedModelLookup => _loaded.Lookup;

    /// <summary>
    /// Whether the current model takes images, from the first of: the model's <c>vision</c> setting, what the llama.cpp server
    /// reports (<c>/props</c>), Anthropic models (yes), else no. Every image check uses this.
    /// </summary>
    public bool Vision => VisionSetting.Value;

    /// <summary>Where <see cref="Vision"/> came from: <c>config</c>, <c>server</c>, <c>Anthropic</c> or <c>default</c> (nothing said).</summary>
    public string VisionSource => VisionSetting.Source;

    /// <summary>
    /// The context window in tokens, from the first of: the model's <c>contextWindow</c>, what the llama.cpp server reports
    /// per slot (<c>/props</c>), else null: unknown, never guessed (automatic compaction waits for a value).
    /// </summary>
    public int? ContextWindow => ModelConfig.ContextWindow ?? _loaded.ContextWindow;

    /// <summary>The reasoning levels the llama.cpp server reported for its loaded model, lowest to highest, or null.</summary>
    public IReadOnlyList<string>? ServerReasoningLevels => _loaded.ReasoningLevels;

    /// <summary>The levels this session offers and checks: the model entry's <c>reasoningLevels</c> when it has them (an override), else what the server reported, else none.</summary>
    public IReadOnlyList<string>? ReasoningLevelNames => ModelConfig.ReasoningLevels?.Names ?? ServerReasoningLevels;

    /// <summary>The slot count the llama.cpp server reported, or null.</summary>
    public int? ServerSlots => _loaded.Slots;

    /// <summary>The environment block as last read, or null when the agent turns it off.</summary>
    public string? Environment { get; private set; }

    /// <summary>The system prompt as sent: the agent's (a reviewer's own instead), what SessionStart hooks added, then the environment block.</summary>
    public string SystemPrompt => string.Join("\n\n", new[] { IsReview ? ReviewSystemPrompt : Agent.SystemPrompt, HookContext, Environment }.Where(p => !string.IsNullOrEmpty(p)));

    private bool IsSingle => _services.Config.App.Providers.TryGetValue(ModelConfig.Provider, out var provider) && provider.Type == ProviderType.Single;

    private (bool Value, string Source) VisionSetting
    {
        get
        {
            if (ModelConfig.Vision is { } configured)
            {
                return (configured, IsSingle ? "server" : "config");
            }

            if (_services.Config.App.Providers[ModelConfig.Provider].Type == ProviderType.Anthropic)
            {
                return (true, "Anthropic");
            }

            return _loaded.Vision is { } seen ? (seen, "server") : (false, "default");
        }
    }

    /// <summary>Starts a new session in <paramref name="folder"/>.</summary>
    /// <param name="services">What the session needs from the outside world.</param>
    /// <param name="sink">Receives the session's events.</param>
    /// <param name="folder">The project folder the session works in.</param>
    /// <param name="agent">The agent to start with; null takes the configured default.</param>
    /// <param name="model">The model to start with; null takes the agent's.</param>
    /// <param name="parentId">The session that starts this one as a child (the session tools); recorded, and named in the environment block.</param>
    public static AgentSession Create(SessionServices services, IRunEventSink sink, string folder, string? agent, string? model, string? parentId = null)
    {
        var info = new SessionInfo { Id = Ids.NewSession(), Folder = Folders.Normalize(folder), ParentId = parentId };
        services.Store.CreateSession(info);
        var session = new AgentSession(services, info, sink, []) { ParentSessionId = parentId };
        session.Claim();
        try
        {
            session.Select(agent ?? services.Config.App.Defaults.Agent, model, effort: null);

            // A new session has shown no model yet: the first one its server reports is no swap.
            session._announcedModel = null;
            session.InitContextEstimate();
        }
        catch
        {
            session.ReleaseClaim();
            services.Store.DeleteSession(info.Id);
            services.Config.Paths.DeleteSessionLogs(info.Id);
            throw;
        }
        return session;
    }

    /// <summary>Opens a stored session; refused when another live process has it.</summary>
    /// <param name="services">What the session needs from the outside world.</param>
    /// <param name="sink">Receives the session's events.</param>
    /// <param name="sessionId">The stored session to open.</param>
    /// <param name="agent">The agent to switch to; null keeps the one the session last used.</param>
    /// <param name="model">The model to switch to; null keeps the one the session last used.</param>
    /// <param name="parentId">Set when the session's parent starts it again as its child; a session a person opens has no parent line.</param>
    /// <param name="fallbackAgent">Takes the place of the agent the session last used when that agent's file is gone; null refuses such a session.</param>
    public static AgentSession Resume(SessionServices services, IRunEventSink sink, string sessionId, string? agent, string? model, string? parentId = null, string? fallbackAgent = null)
    {
        var info = services.Store.GetSession(sessionId) ?? throw new SessionException($"No session {sessionId}.");
        if (parentId is not null)
        {
            info.ParentId = parentId;
        }

        var session = new AgentSession(services, info, sink, []) { ParentSessionId = parentId };

        // The history is read under the lock: another kc can't be appending to it meanwhile.
        session.Claim();
        try
        {
            session._messages.AddRange(services.Store.Messages(sessionId));
            session.FilesRead.Restore(services.Store.FileReads(sessionId));
            session.MarkInterrupted();
            string? saved = info.LastModel;
            session.Select(agent ?? session.LastAgentOr(fallbackAgent), model ?? info.LastModel, info.ReasoningEffort);

            // The model the session was saved with is the one its user last saw: a server that has another loaded now is a swap.
            if (session.IsSingle && saved is not null && services.Config.App.SameModel(saved, session.Model.Name))
            {
                session._announcedModel ??= saved;
            }

            session.InitContextEstimate();
        }
        catch
        {
            session.ReleaseClaim();
            throw;
        }
        return session;
    }

    /// <summary>Whether <paramref name="path"/> is in the scratchpad of a session this one started: a parent has full access to its children's.</summary>
    public bool IsChildScratchpad(string path)
    {
        string relative = Path.GetRelativePath(_services.Config.Paths.LogsDir, Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal))
        {
            return false;
        }

        string childId = relative.Split(Path.DirectorySeparatorChar, 2)[0];
        return _services.Store.GetSession(childId)?.ParentId == Id && ToolPaths.IsInside(path, _services.Config.Paths.SessionScratchDir(childId));
    }

    /// <summary>The text of the last answer the model finished writing, or null before there is one. Safe to call while a run goes on.</summary>
    public string? LastAnswer()
    {
        lock (_messagesLock)
        {
            return _messages.LastOrDefault(m => m.Role == Role.Assistant && m.State != MessageState.Streaming && m.Text.Length > 0)?.Text;
        }
    }

    /// <summary>The text of the last reply of the run, or null when that reply wrote none (earlier steps' text is not its answer).</summary>
    public string? FinalReply()
    {
        lock (_messagesLock)
        {
            return _messages.LastOrDefault(m => m.Role == Role.Assistant && m.State != MessageState.Streaming && !IsCompaction(m))?.Text is { Length: > 0 } text ? text : null;
        }
    }

    public void Dispose()
    {
        if (IsSubAgent || _disposed)
        {
            return;
        }

        _disposed = true;
        _titleCancel?.Cancel();
        _titleCancel?.Dispose();
        Mcp.DisposeAsync().AsTask().GetAwaiter().GetResult();
        ReleaseClaim();

        // A session in which nothing was ever sent is not kept, nor is its log folder.
        if (_services.Store.GetSession(Id) is { Started: false })
        {
            _services.Store.DeleteSession(Id);
            _services.Config.Paths.DeleteSessionLogs(Id);
        }
    }

    /// <summary>Puts an event on the session's stream for what happened around the loop (a console command).</summary>
    public void Emit(SessionEvent e) => _sink.Emit(e);

    /// <summary>Emits a notice for the user (shown in the UI, on stderr headless) and logs it.</summary>
    public void Notify(string message)
    {
        Log.Write(message);
        _sink.Emit(new Notice(message));
    }

    // ---- agent, model, effort
    public void SwitchAgent(string name) => Select(name, null, ReasoningEffort);

    /// <summary>Reads the agent again from the config (after its file changed), keeping the session's model and reasoning effort.</summary>
    public void ReloadAgent() => Select(Agent.Name, Model.Name, ReasoningEffort);

    /// <summary>Switches to an enabled model; a missing or disabled one is refused (unlike a stored reference, which falls back to the default).</summary>
    public void SwitchModel(string name)
    {
        if (!_services.Config.App.IsAvailable(name))
        {
            throw new SessionException($"Model '{name}' is not available. Models: {string.Join(", ", _services.Config.App.AvailableModels)}.{_services.Config.App.FullNameHint(name)}");
        }

        Select(Agent.Name, name, ReasoningEffort);
    }

    /// <summary>
    /// Moves the session to another folder (<c>/cd</c>): the process's working folder, the session's folder in the
    /// store, the system prompt (context files and environment block) and a synthetic note for the model. Relative
    /// paths resolve against the current folder; <c>%USERPROFILE%</c> and a leading <c>~</c> expand. MCP servers keep
    /// running. Returns the new folder.
    /// </summary>
    public string ChangeFolder(string folder)
    {
        string expanded = KitsunePaths.Expand(folder.Trim().Trim('"'));

        string target = Folders.Normalize(Path.IsPathRooted(expanded) ? expanded : Path.Combine(WorkingFolder, expanded));
        if (!Directory.Exists(target))
        {
            throw new SessionException($"Folder {target} does not exist.");
        }

        string old = WorkingFolder;
        if (Folders.Key(old) == Folders.Key(target))
        {
            return target;
        }

        Directory.SetCurrentDirectory(target);
        Info.Folder = target;
        try
        {
            Select(Agent.Name, Model.Name, ReasoningEffort);
        }
        catch
        {
            // The agent can't be loaded from the new folder: the session stays where it was.
            Info.Folder = old;
            Directory.SetCurrentDirectory(old);
            throw;
        }
        AddUserMessage($"Working folder changed from {old} to {target}.", synthetic: true, source: "working folder");
        Log.Write($"working folder changed from {old} to {target}");
        _ = Mcp.FolderChangedAsync(CancellationToken.None);
        return target;
    }

    public void SetReasoningEffort(string? effort)
    {
        WaitForLoadedModel();
        if (effort is not null && ReasoningLevelNames is { } levels && !levels.Contains(effort))
        {
            throw new SessionException($"'{effort}' is not a reasoning level of {Model.Name} ({string.Join(", ", levels)}).");
        }

        ReasoningEffort = effort;
        Info.ReasoningEffort = effort;
        _services.Store.UpdateSession(Info);
        RaiseChanged();
    }

    /// <summary>
    /// Blocks the calling thread until the server lookup of the loaded model is done (it is bounded by its own timeout; this waits 5 s at most), so a
    /// check against the levels it reports does not run before they are known. The lookup runs on the thread pool and never needs the caller's
    /// thread, so this cannot deadlock. A caller on a UI thread waits first, with a dialog, and this then returns at once.
    /// </summary>
    public void WaitForLoadedModel()
    {
        if (!LoadedModelLookup.IsCompleted)
        {
            LoadedModelLookup.Wait(LoadedModelWait);
        }
    }

    public void QueueMessage(string text, IReadOnlyList<ToolImage>? images = null) => _queue.Add(text, images);

    /// <summary>
    /// Queues a message only while the run can still take it: false once the run is past its last step. A front end that
    /// doesn't start another turn itself (plain <c>kc run</c>) uses this so a late message is refused instead of dropped.
    /// </summary>
    public bool TryQueueMessage(string text, IReadOnlyList<ToolImage>? images = null) => _queue.TryAdd(text, images);

    /// <summary>Removes and returns the newest queued message, or null when none is waiting.</summary>
    public QueuedMessage? UnqueueNewest() => _queue.GiveBackNewest();

    /// <summary>Removes and returns the oldest queued message, or null when none is waiting.</summary>
    public QueuedMessage? UnqueueOldest() => _queue.TakeOldest();

    /// <summary>The queued messages, oldest first, as they wait.</summary>
    public IReadOnlyList<QueuedMessage> Queued() => _queue.Waiting();

    /// <summary>Removes and returns the queued message <paramref name="id"/>; null when it is not waiting (it may have been taken into the turn).</summary>
    public QueuedMessage? Unqueue(string id) => _queue.GiveBack(id);

    /// <summary>Removes and returns every queued message, oldest first, for whoever sent them to have back: no turn takes them.</summary>
    public IReadOnlyList<QueuedMessage> ReturnQueued() => _queue.GiveBackAll();

    /// <summary>Removes and returns every queued message, oldest first, to go into a turn.</summary>
    public IReadOnlyList<QueuedMessage> UnqueueAll() => _queue.TakeAll();

    /// <summary>
    /// Runs the SessionStart hooks (source <c>startup</c>, <c>resume</c> or <c>compact</c>). Their context replaces any
    /// earlier one and is sent after the system prompt from the next call on.
    /// </summary>
    public Task StartAsync(string source, CancellationToken cancellationToken) => _hooks.StartAsync(source, cancellationToken);

    /// <summary>Reads the environment block again (git state included).</summary>
    public void RefreshEnvironment()
    {
        // Git can be slow, so the lock the UI's getters take is held only to read the model name. Refreshes run one at a time
        // and read the name inside their turn, so the last one to run always has the newest.
        lock (_environmentLock)
        {
            var shell = BuiltInTools.ResolveShell(Agent.Config, _services.Config.App, Setup.ShellDetector.Detect);
            Environment = Agent.Config.Environment
                ? EnvironmentBlock.Build(
                    WorkingFolder,
                    Processes.ShellRunner.DisplayName(shell.Kind),
                    ModelConfig,
                    _services.Config.App.Providers[ModelConfig.Provider].Type,
                    _loaded.Name,
                    DateTimeOffset.Now,
                    StartedByLine(),
                    ScratchDir)
                : null;
        }
    }

    /// <summary>The messages the model sees: complete ones only; incomplete and interrupted replies stay in storage.</summary>
    public IReadOnlyList<Message> Context() => ContextOf(_messages);

    private static string TitleFrom(string prompt)
    {
        string line = prompt.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..57] + "...";
    }

    /// <summary>Takes the session lock (so no other kc has the session open) and records this process as the live one.</summary>
    private void Claim()
    {
        _lock = SessionLock.TryAcquire(LogDir) ?? throw new SessionLockedException(SessionLock.OpenElsewhere(Id, Info.LivePid));
        Directory.CreateDirectory(ScratchDir);
        Info.LivePid = _services.ProcessId;
        _services.Store.UpdateSession(Info);
    }

    private void ReleaseClaim()
    {
        _services.Store.Release(Id, _services.ProcessId);
        _lock?.Dispose();
        _lock = null;
        Info.LivePid = null;
    }

    /// <summary>The agent the session last used; when its file is gone, <paramref name="fallback"/> takes its place and the user is told.</summary>
    private string LastAgentOr(string? fallback)
    {
        var config = _services.Config;
        string last = Info.LastAgent ?? config.App.Defaults.Agent;
        if (fallback is null || config.Agents.ContainsKey(last))
        {
            return last;
        }

        Notify($"Agent '{last}' no longer exists; using '{fallback}'.");
        return fallback;
    }

    private void Select(string agentName, string? modelName, string? effort)
    {
        var config = _services.Config;
        var agentConfig = config.Agent(agentName);
        string wanted = modelName ?? agentConfig.Model ?? config.App.DefaultModelName
            ?? throw new SessionException("No model is configured: add a provider and a model with /providers, or put a provider file in providers/.");
        string model = wanted;
        string? previous = Model?.Name;
        if (!config.App.IsAvailable(wanted))
        {
            // A name without a provider (a bare key, as an older stored session or agent file has) is never taken for one that is gone.
            if (!config.App.NamesProvider(wanted) && (!wanted.Contains('/') || config.App.FullNameHint(wanted).Length > 0))
            {
                throw new SessionException($"No model named '{wanted}'. Models: {string.Join(", ", config.App.AvailableModels)}.{config.App.FullNameHint(wanted)}");
            }

            // Gone from the provider files or disabled: the default model takes its place, and the user is told.
            model = config.App.DefaultModelName ?? throw new SessionException($"Model '{wanted}' is not available and there is no default model.");
            Notify($"Model '{wanted}' is not available (it is missing or disabled); using the default model '{model}'.");
        }

        // Another name for the single model the session is already on keeps the name the server gave it.
        if (previous is not null && config.App.SameModel(model, previous))
        {
            model = previous;
        }

        var modelConfig = config.Model(model);
        Agent = AgentProfile.Load(agentConfig, WorkingFolder);
        if (!IsSubAgent)
        {
            foreach (var warning in agentConfig.Warnings)
            {
                Notify(warning);
            }
        }

        ModelConfig = modelConfig;
        Model = RefOf(model, modelConfig);
        model = Model.Name;
        if (previous is null || !config.App.SameModel(model, previous))
        {
            _announcedModel = IsSingle && !ModelConfig.IsOffline ? model : null;
        }

        ReasoningEffort = effort;
        _hooks.Use(agentConfig);

        // The loaded-model facts are reset for the new model before the tools describe it.
        LookUpLoadedModel(model);
        BuildTools();
        RefreshEnvironment();
        _services.Store.SaveAgentSnapshot(Id, Agent.Snapshot);
        Info.LastAgent = Agent.Name;
        Info.LastModel = model;
        Info.ReasoningEffort = effort;
        _services.Store.UpdateSession(Info);
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            Log.Write("a listener of the session's changes failed", e);
        }
    }

    private void RaiseQueuedReturned()
    {
        try
        {
            QueuedReturned?.Invoke();
        }
        catch (Exception e)
        {
            Log.Write("a listener of the session's returned messages failed", e);
        }
    }

    private void SetWorking(bool working)
    {
        if (!working && _goalLoopActive)
        {
            return;
        }

        if (!working)
        {
            ArmSchedule();
        }

        Volatile.Write(ref _working, working);
        RaiseChanged();
    }

    /// <summary>
    /// The model a name stands for. A <c>single</c> provider's is named after what its server has loaded; until the server has answered,
    /// it keeps the name it was asked for.
    /// </summary>
    private ModelRef RefOf(string name, ModelConfig model) =>
        new(_services.Config.App.SingleProviderOf(name) is not null && !model.IsOffline ? model.FullName : name, model.Provider, model.Id);

    /// <summary>
    /// The start of every turn on a <c>single</c> provider's model: asks the server what it has loaded and takes that. A model other than the
    /// one the user last saw is told in one notice, with what the conversation may not fit; a picked reasoning level the model does not
    /// offer is dropped. The session's last model is stored as the loaded one.
    /// </summary>
    private async Task FollowServerAsync()
    {
        _loaded.Lookup = ProbeSingleAsync(_loaded.Alias ?? Model.Name);
        await LoadedModelLookup;
        if (ModelConfig.IsOffline || IsSubAgent)
        {
            return;
        }

        string? dropped = ReasoningEffort is { } effort && ReasoningLevelNames?.Contains(effort) != true ? effort : null;
        if (dropped is not null)
        {
            ReasoningEffort = null;
        }

        if (_announcedModel is { } was && was != Model.Name)
        {
            Notify(SwapNotice(was, dropped));
        }
        else if (dropped is not null)
        {
            Notify(DroppedLevel(dropped));
        }

        _announcedModel = Model.Name;
        if (Info.LastModel != Model.Name || Info.ReasoningEffort != ReasoningEffort)
        {
            Info.LastModel = Model.Name;
            Info.ReasoningEffort = ReasoningEffort;
            _services.Store.UpdateSession(Info);
        }
    }

    private string SwapNotice(string was, string? dropped)
    {
        var text = new StringBuilder($"The server of {ModelConfig.Provider} now has {Model.Name} loaded (was {was}).");
        if (ContextWindow is { } window && ContextEstimate > window)
        {
            text.Append(System.FormattableString.Invariant($" The conversation ({ContextEstimate:N0} tokens) is larger than its context window ({window:N0})."));
        }

        if (!Vision && HoldsImages())
        {
            text.Append($" The conversation holds images and {Model.Name} does not take them; they are sent as placeholders.");
        }

        if (dropped is not null)
        {
            text.Append(' ').Append(DroppedLevel(dropped));
        }

        return text.ToString();
    }

    private string DroppedLevel(string level) =>
        $"The reasoning level '{level}' is not one {Model.Name} offers ({(ReasoningLevelNames is { } levels ? string.Join(", ", levels) : "it has none")}); none is sent, so the server's default applies.";

    private bool HoldsImages() => Context().Any(m => m.Parts.Any(p => p is ImagePart || p is ToolCallPart { Images.Count: > 0 }));

    /// <summary>The tools describe the models by name; a <c>single</c> provider's model changes its name with what the server has loaded.</summary>
    private void BuildTools()
    {
        _toolsBuiltFor = Model.Name;
        _tools = _services.Tools(Agent, this);
    }

    /// <summary>Why a turn on an offline <c>single</c> model fails.</summary>
    private string OfflineMessage() =>
        $"The server of {ModelConfig.Provider} ({_services.Config.App.Providers[ModelConfig.Provider].BaseUrl}) does not answer, so {ModelConfig.FullName} has no model loaded; nothing was sent. Start the server, or switch to another model.";

    private void LookUpLoadedModel(string modelAlias)
    {
        if (!_loaded.StartOver(modelAlias))
        {
            return;
        }

        if (IsSingle)
        {
            _loaded.Lookup = ProbeSingleAsync(modelAlias);
            return;
        }

        bool needsContext = ModelConfig.ContextWindow is null;
        bool needsAnAnswer = string.IsNullOrWhiteSpace(ModelConfig.Name) || ModelConfig.Vision is null || needsContext || ModelConfig.ReasoningLevels is null;
        string provider = ModelConfig.Provider;
        if (!needsAnAnswer || !_services.Config.App.Providers[provider].ReportsLoadedModel)
        {
            return;
        }

        if (_services.Providers.For(provider) is ILoadedModelLookup lookup)
        {
            _loaded.Ask(modelAlias, provider, lookup, askSlots: needsContext, Log, RefreshEnvironmentInTheBackground);
        }
    }

    private void RefreshEnvironmentInTheBackground()
    {
        try
        {
            RefreshEnvironment();
        }
        catch (Exception e)
        {
            Log.Write($"could not rebuild the environment block: {e.Message}");
        }
    }

    /// <summary>
    /// Asks a <c>single</c> provider's server what it has loaded (and the servers of the other <c>single</c> providers the agent may delegate to,
    /// for the tools' model lists), and takes the answer as the session's model unless another model was chosen meanwhile.
    /// </summary>
    private Task ProbeSingleAsync(string modelAlias)
    {
        var app = _services.Config.App;
        string provider = ModelConfig.Provider;
        var others = Agent.Config.DelegateModels.Select(app.SingleProviderOf).OfType<string>().Where(p => p != provider).Distinct().ToList();
        return Task.Run(async () =>
        {
            var probes = others.Select(p => SingleModel.ProbeAsync(app, _services.Providers, p, CancellationToken.None)).ToList();
            var model = await SingleModel.ProbeAsync(app, _services.Providers, provider, CancellationToken.None);
            await Task.WhenAll(probes);
            bool taken = _loaded.IfStillFor(modelAlias, () =>
            {
                ModelConfig = model;
                Model = new ModelRef(model.FullName, provider, model.Id);
            });
            if (!taken)
            {
                return;
            }

            Log.Write(model.IsOffline ? $"{provider} does not answer" : $"{provider} has {model.Key} loaded");
            RefreshEnvironmentInTheBackground();
        });
    }

    /// <summary>The "started by" line of a child session: who its user messages and its questions and permission requests come from and go to.</summary>
    private string? StartedByLine()
    {
        if (IsReview)
        {
            return $"session {Id} (agent {Agent.Name}) started this run as a reviewer. You end it by calling {ReviewAnswerTool.ToolName}; nobody can be asked; permission asks are declined.";
        }

        if (IsSubAgent)
        {
            return $"session {Id} (agent {Agent.Name}) started this run as a sub-agent. Your final message is your answer; nobody can be asked; permission asks are declined.";
        }

        if (ParentSessionId is not { } parent)
        {
            return null;
        }

        string agent = _services.Store.GetSession(parent)?.LastAgent ?? "unknown agent";
        return $"session {parent} (agent {agent}) started this session. Its messages arrive as your user messages; your questions and permission requests go to it, not to a person.";
    }

    /// <summary>A message the user sent during a run. It joins the conversation as a user message at the next step boundary.</summary>
    public sealed record QueuedMessage(string Text, IReadOnlyList<ToolImage>? Images)
    {
        private static int _lastId;

        /// <summary>Names the message while it waits (<c>q1</c>, <c>q2</c>, ...), so it can be taken back whatever has been taken into the turn since.</summary>
        public string Id { get; } = "q" + Interlocked.Increment(ref _lastId);
    }
}
