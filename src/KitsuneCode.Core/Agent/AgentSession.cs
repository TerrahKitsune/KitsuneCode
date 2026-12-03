using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Hooks;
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
    // ---- hooks

    /// <summary>How many Stop-hook continues in a row (with no tool call in between) a run allows.</summary>
    public const int MaxStopContinues = 5;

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

    // ---- steering: messages sent during a run
    private readonly List<QueuedMessage> _queued = [];

    private readonly object _loadedModelLock = new();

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

    /// <summary>True while a run is going (a prompt, a continue or a sub-agent task): a compaction then is mid-turn and the model is told to carry on.</summary>
    private bool _runInProgress;

    private bool _queueClosed;
    private bool _dropQueuedAtNextRun;

    private Task? _starting;

    private string? _toolsBuiltFor;
    private string? _loadedModelName;
    private bool? _serverVision;
    private int? _serverContext;
    private int? _serverSlots;
    private IReadOnlyList<string>? _serverLevels;
    private string? _loadedModelFor;

    private AgentSession(SessionServices services, SessionInfo info, IRunEventSink sink, List<Message> messages)
    {
        _services = services;
        _sink = sink;
        Info = info;
        _messages = messages;
        Permissions = new SessionPermissions();
        Log = new FileLog(Path.Combine(services.Config.Paths.SessionLogDir(info.Id), "session.log"));
        FilesRead = new FileReadTracker((path, stamp) => services.Store.SaveFileRead(info.Id, path, stamp));
        if (services.ChildLauncher is { } launcher)
        {
            Children = new Sessions.ChildSessions(info.Id, () => WorkingFolder, new Control.SessionControl(services.Config.Paths, services.Store), services.Store, launcher, services.Config.Paths);
        }

        LastUsage = services.Store.Usage(info.Id).LastOrDefault(u => u.Purpose.Length == 0);

        // The session waits in its subagent call while sub-agents run, so any elicitation then comes from one of theirs: nobody can answer it.
        Mcp = new McpServers(services.Config.Mcp, () => WorkingFolder, new SubAgentElicitation(services.Elicitation, () => Volatile.Read(ref _subAgentsRunning) > 0), Log, services.Config.Paths.McpCacheDir, services.Config.Paths.SessionScratchDir(info.Id))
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
        Info = parent.Info;
        _messages = [];
        Permissions = new SessionPermissions(parent.Permissions);
        Log = parent.Log;
        FilesRead = parent.FilesRead;
        Mcp = parent.Mcp;
        SubagentId = subagentId;
        _parent = parent;
    }

    /// <summary>Raised when something the status shows changed: agent, model, reasoning effort, title, folder, the tools on offer, running or idle. May be raised on any thread.</summary>
    public event Action? Changed;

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

    public HookRunner Hooks { get; private set; } = null!;

    /// <summary>What SessionStart hooks added; sent after the system prompt.</summary>
    public string? HookContext { get; private set; }

    /// <summary>
    /// The effort sent with the next call: the session's choice, else the agent's, else the model's. On a <c>single</c> provider's model the
    /// levels are the server's, so only a level picked in the session is sent; without one the server's default applies.
    /// </summary>
    public string? EffectiveEffort => IsSingle ? ReasoningEffort : ReasoningEffort ?? Agent.Config.ReasoningEffort ?? ModelConfig.ReasoningEffort;

    /// <summary>Whether the model owes a reply: what it sees ends with a user message or with tool results, not with an answer.</summary>
    public bool CanContinue => Context().LastOrDefault() is { } last && (last.Role == Role.User || last.ToolCalls.Any());

    public bool HasQueued
    {
        get
        {
            lock (_queued)
            {
                return _queued.Count > 0;
            }
        }
    }

    public int QueuedCount
    {
        get
        {
            lock (_queued)
            {
                return _queued.Count;
            }
        }
    }

    /// <summary>
    /// Asks the llama.cpp server which model it has loaded, in the background, once per model chosen in the session;
    /// the environment block is rebuilt when the answer arrives. A model with a configured name needs no answer. A
    /// failed lookup leaves no name and isn't retried until the model changes.
    /// </summary>
    public Task LoadedModelLookup { get; private set; } = Task.CompletedTask;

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
    public int? ContextWindow
    {
        get
        {
            lock (_loadedModelLock)
            {
                return ModelConfig.ContextWindow ?? _serverContext;
            }
        }
    }

    /// <summary>The reasoning levels the llama.cpp server reported for its loaded model, lowest to highest, or null.</summary>
    public IReadOnlyList<string>? ServerReasoningLevels
    {
        get
        {
            lock (_loadedModelLock)
            {
                return _serverLevels;
            }
        }
    }

    /// <summary>The levels this session offers and checks: the model entry's <c>reasoningLevels</c> when it has them (an override), else what the server reported, else none.</summary>
    public IReadOnlyList<string>? ReasoningLevelNames => ModelConfig.ReasoningLevels?.Names ?? ServerReasoningLevels;

    /// <summary>The slot count the llama.cpp server reported, or null.</summary>
    public int? ServerSlots
    {
        get
        {
            lock (_loadedModelLock)
            {
                return _serverSlots;
            }
        }
    }

    /// <summary>The environment block as last read, or null when the agent turns it off.</summary>
    public string? Environment { get; private set; }

    /// <summary>The system prompt as sent: the agent's, what SessionStart hooks added, then the environment block.</summary>
    public string SystemPrompt => string.Join("\n\n", new[] { Agent.SystemPrompt, HookContext, Environment }.Where(p => !string.IsNullOrEmpty(p)));

    private bool IsSingle => _services.Config.App.Providers.TryGetValue(ModelConfig.Provider, out var provider) && provider.Type == ProviderType.Single;

    private (bool Value, string Source) VisionSetting
    {
        get
        {
            lock (_loadedModelLock)
            {
                if (ModelConfig.Vision is { } configured)
                {
                    return (configured, IsSingle ? "server" : "config");
                }

                if (_services.Config.App.Providers[ModelConfig.Provider].Type == ProviderType.Anthropic)
                {
                    return (true, "Anthropic");
                }

                return _serverVision is { } seen ? (seen, "server") : (false, "default");
            }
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
    public static AgentSession Resume(SessionServices services, IRunEventSink sink, string sessionId, string? agent, string? model, string? parentId = null)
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
            session.Select(agent ?? info.LastAgent ?? services.Config.App.Defaults.Agent, model ?? info.LastModel, info.ReasoningEffort);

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
        if (expanded == "~" || expanded.StartsWith("~/") || expanded.StartsWith("~\\"))
        {
            expanded = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile) + expanded[1..];
        }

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

    // ---- the loop

    /// <summary>
    /// Runs one turn: the prompt, then model calls and tool calls until the model stops, a limit is hit, the run is
    /// cancelled or the provider fails. <paramref name="limits"/> overrides the agent's own limits field by field.
    /// </summary>
    public async Task<RunResult> RunAsync(string prompt, CancellationToken cancellationToken, bool synthetic = false, RunLimits? limits = null, IReadOnlyList<ToolImage>? images = null)
    {
        _runInProgress = true;
        SetWorking(true);
        try
        {
            return await RunCoreAsync(prompt, cancellationToken, synthetic, limits, images, null);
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
    public async Task<RunResult> ContinueAsync(CancellationToken cancellationToken)
    {
        _runInProgress = true;
        SetWorking(true);
        try
        {
            return await RunCoreAsync(null, cancellationToken, false, null, null, null);
        }
        finally
        {
            _runInProgress = false;
            _runTotals = null;
            _runLimits = null;
            SetWorking(false);
        }
    }

    public void QueueMessage(string text, IReadOnlyList<ToolImage>? images = null)
    {
        lock (_queued)
        {
            _queued.Add(new QueuedMessage(text, images));
        }

        RaiseChanged();
    }

    /// <summary>
    /// Queues a message only while the run can still take it: false once the run is past its last step. A front end that
    /// doesn't start another turn itself (plain <c>kc run</c>) uses this so a late message is refused instead of dropped.
    /// </summary>
    public bool TryQueueMessage(string text, IReadOnlyList<ToolImage>? images = null)
    {
        lock (_queued)
        {
            if (_queueClosed)
            {
                return false;
            }

            _queued.Add(new QueuedMessage(text, images));
        }

        RaiseChanged();
        return true;
    }

    /// <summary>Removes and returns the newest queued message, or null when none is waiting.</summary>
    public QueuedMessage? UnqueueNewest()
    {
        QueuedMessage newest;
        lock (_queued)
        {
            if (_queued.Count == 0)
            {
                return null;
            }

            newest = _queued[^1];
            _queued.RemoveAt(_queued.Count - 1);
        }

        RaiseChanged();
        return newest;
    }

    /// <summary>Removes and returns the oldest queued message, or null when none is waiting.</summary>
    public QueuedMessage? UnqueueOldest()
    {
        QueuedMessage oldest;
        lock (_queued)
        {
            if (_queued.Count == 0)
            {
                return null;
            }

            oldest = _queued[0];
            _queued.RemoveAt(0);
        }

        RaiseChanged();
        return oldest;
    }

    /// <summary>The queued messages, oldest first, as they wait.</summary>
    public IReadOnlyList<QueuedMessage> Queued()
    {
        lock (_queued)
        {
            return [.. _queued];
        }
    }

    /// <summary>Removes and returns the queued message <paramref name="id"/>; null when it is not waiting (it may have been taken into the turn).</summary>
    public QueuedMessage? Unqueue(string id)
    {
        QueuedMessage? found;
        lock (_queued)
        {
            found = _queued.FirstOrDefault(q => q.Id == id);
            if (found is null)
            {
                return null;
            }

            _queued.Remove(found);
        }

        RaiseChanged();
        return found;
    }

    /// <summary>Removes and returns every queued message, oldest first.</summary>
    public IReadOnlyList<QueuedMessage> UnqueueAll()
    {
        List<QueuedMessage> all;
        lock (_queued)
        {
            all = _queued.ToList();
            _queued.Clear();
        }

        if (all.Count > 0)
        {
            RaiseChanged();
        }

        return all;
    }

    /// <summary>
    /// Runs the SessionStart hooks (source <c>startup</c>, <c>resume</c> or <c>compact</c>). Their context replaces any
    /// earlier one and is sent after the system prompt from the next call on.
    /// </summary>
    public Task StartAsync(string source, CancellationToken cancellationToken)
    {
        // A run waits for this, so a message sent right after opening sees the hooks' context in either front end.
        var starting = StartCoreAsync(source, cancellationToken);
        _starting = starting.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return starting;
    }

    /// <summary>The fields every hook gets.</summary>
    public JsonObject HookInput(string hookEvent) => new()
    {
        ["session_id"] = Id, ["cwd"] = WorkingFolder, ["hook_event_name"] = hookEvent,
        ["timestamp"] = Timestamps.Utc(DateTimeOffset.UtcNow), ["agent"] = Agent.Name, ["model"] = Model.Name,
    };

    /// <summary>Reads the environment block again (git state included).</summary>
    public void RefreshEnvironment()
    {
        // Git can be slow, so the lock the UI's getters take is held only to read the model name. Refreshes run one at a time
        // and read the name inside their turn, so the last one to run always has the newest.
        lock (_environmentLock)
        {
            string? loadedName;
            lock (_loadedModelLock)
            {
                loadedName = _loadedModelName;
            }

            var shell = BuiltInTools.ResolveShell(Agent.Config, _services.Config.App, Setup.ShellDetector.Detect);
            Environment = Agent.Config.Environment
                ? EnvironmentBlock.Build(
                    WorkingFolder,
                    Processes.ShellRunner.DisplayName(shell.Kind),
                    ModelConfig,
                    _services.Config.App.Providers[ModelConfig.Provider].Type,
                    loadedName,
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
        Hooks = new HookRunner(agentConfig, Log, () => WorkingFolder);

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

    private void SetWorking(bool working)
    {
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
        LoadedModelLookup = ProbeSingleAsync(_loadedModelFor ?? Model.Name);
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

    /// <summary>A null <paramref name="prompt"/> continues the history as it is (<see cref="ContinueAsync"/>).</summary>
    private async Task<RunResult> RunCoreAsync(string? prompt, CancellationToken cancellationToken, bool synthetic, RunLimits? limits, IReadOnlyList<ToolImage>? images, Totals? parentTotals)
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
            return Done("error", ExitCode.Failure);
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
        lock (_queued)
        {
            _queueClosed = false;
        }

        try
        {
            if (_starting is { } starting)
            {
                await starting.WaitAsync(token);
            }

            await _tools.PrepareAsync(token);
            if (!synthetic)
            {
                _outputLimitRetries = 0;
            }

            if (prompt is not null)
            {
                AddUserMessage(prompt, synthetic, images);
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
            return Done("error", ExitCode.Failure);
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

        RunResult Done(string reason, int exit)
        {
            ReportProgress(totals, done: true);
            CloseQueue();
            if (prompt is not null && !promptStored && !synthetic)
            {
                _unstoredPrompt = prompt;
            }

            if (reason == "cancelled")
            {
                _dropQueuedAtNextRun = true;
            }

            var result = new RunResult(reason, exit, totals.ToEvent(watch.ElapsedMilliseconds));
            _sink.Emit(new RunDone(result.Finish, result.ExitCode, result.Totals));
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

    /// <summary>Closes the queue to <see cref="TryQueueMessage"/> when nothing is waiting, in one step, so no message can arrive between the check and the run ending.</summary>
    private bool CloseQueueIfEmpty()
    {
        lock (_queued)
        {
            if (_queued.Count > 0)
            {
                return false;
            }

            _queueClosed = true;
            return true;
        }
    }

    private void CloseQueue()
    {
        lock (_queued)
        {
            _queueClosed = true;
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

    private async Task StartCoreAsync(string source, CancellationToken cancellationToken)
    {
        if (!Hooks.Has("SessionStart"))
        {
            return;
        }

        var input = HookInput("SessionStart");
        input["source"] = source;
        var outcome = await Hooks.RunAsync("SessionStart", input, null, cancellationToken);
        HookContext = outcome.AdditionalContext;
        if (HookContext is not null)
        {
            Log.Write($"SessionStart ({source}) added {HookContext.Length} chars of context");
        }
    }

    /// <summary>The fields every hook gets, plus where the context stands: <c>context_tokens</c>, <c>context_window</c> (null when unknown) and <c>max_output_tokens</c>. For Stop, PreCompact and PostCompact.</summary>
    private JsonObject ContextHookInput(string hookEvent)
    {
        var input = HookInput(hookEvent);
        input["context_tokens"] = ContextEstimate;
        input["context_window"] = ContextWindow;
        input["max_output_tokens"] = ModelConfig.NoOutputLimit ? null : ModelConfig.MaxOutputTokens;
        return input;
    }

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
        lock (_loadedModelLock)
        {
            if (modelAlias == _loadedModelFor)
            {
                return;
            }

            _loadedModelFor = modelAlias;
            _loadedModelName = null;
            _serverVision = null;
            _serverContext = null;
            _serverSlots = null;
            _serverLevels = null;
        }
        LoadedModelLookup = Task.CompletedTask;
        if (IsSingle)
        {
            LoadedModelLookup = ProbeSingleAsync(modelAlias);
            return;
        }
        bool needsName = string.IsNullOrWhiteSpace(ModelConfig.Name);
        bool needsVision = ModelConfig.Vision is null;
        bool needsContext = ModelConfig.ContextWindow is null;
        bool needsLevels = ModelConfig.ReasoningLevels is null;
        if (!_services.Config.App.Providers[ModelConfig.Provider].ReportsLoadedModel || !(needsName || needsVision || needsContext || needsLevels))
        {
            return;
        }

        if (_services.Providers.For(ModelConfig.Provider) is not ILoadedModelLookup lookup)
        {
            return;
        }

        string provider = ModelConfig.Provider;
        LoadedModelLookup = Task.Run(async () =>
        {
            LoadedModelInfo? info = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                info = await lookup.LoadedModelAsync(timeout.Token, askSlots: needsContext);
            }
            catch (Exception e)
            {
                Log.Write($"could not read the loaded model from {provider}: {e.Message}");
            }
            if (info is null)
            {
                return;
            }

            lock (_loadedModelLock)
            {
                if (_loadedModelFor != modelAlias)
                {
                    return;
                }

                _loadedModelName = info.Name;
                _serverVision = info.Vision;
                _serverContext = info.ContextWindow;
                _serverSlots = info.Slots;
                _serverLevels = info.ReasoningLevels;
            }
            try
            {
                RefreshEnvironment();
            }
            catch (Exception e)
            {
                Log.Write($"could not rebuild the environment block: {e.Message}");
            }
        });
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
            lock (_loadedModelLock)
            {
                if (_loadedModelFor != modelAlias)
                {
                    return;
                }

                ModelConfig = model;
                Model = new ModelRef(model.FullName, provider, model.Id);
            }
            Log.Write(model.IsOffline ? $"{provider} does not answer" : $"{provider} has {model.Key} loaded");
            try
            {
                RefreshEnvironment();
            }
            catch (Exception e)
            {
                Log.Write($"could not rebuild the environment block: {e.Message}");
            }
        });
    }

    /// <summary>The "started by" line of a child session: who its user messages and its questions and permission requests come from and go to.</summary>
    private string? StartedByLine()
    {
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

    private async Task<string?> StopHookAsync(Message reply, bool active, CancellationToken cancellationToken)
    {
        if (IsSubAgent || !Hooks.Has("Stop"))
        {
            return null; // the Stop hooks are the session's, run once for its own turn
        }

        var input = ContextHookInput("Stop");
        input["last_assistant_message"] = reply.Text;
        input["stop_hook_active"] = active;
        input["finish_reason"] = reply.Finish;
        var outcome = await Hooks.RunAsync("Stop", input, null, cancellationToken);
        return outcome.Block ? outcome.Reason : null;
    }

    private async Task<ToolResult?> PreToolUseAsync(ToolCallPart call, CancellationToken cancellationToken)
    {
        if (!Hooks.Has("PreToolUse"))
        {
            return null;
        }

        var outcome = await Hooks.RunAsync("PreToolUse", ToolHookInput("PreToolUse", call), call.Tool, cancellationToken);
        return outcome.Block ? ToolResult.Deny(outcome.Reason!) : null;
    }

    private async Task<ToolResult> PostToolUseAsync(ToolCallPart call, ToolResult result, CancellationToken cancellationToken)
    {
        if (result.Denied)
        {
            return result;
        }

        string hookEvent = result.IsError ? "PostToolUseFailure" : "PostToolUse";
        if (!Hooks.Has(hookEvent))
        {
            return result;
        }

        var input = ToolHookInput(hookEvent, call);
        if (result.IsError)
        {
            input["error"] = result.Output;
        }
        else
        {
            input["tool_response"] = new JsonObject { ["llmContent"] = new JsonArray(new JsonObject { ["text"] = result.Output }) };
        }

        var outcome = await Hooks.RunAsync(hookEvent, input, call.Tool, cancellationToken);
        if (outcome.AdditionalContext is not { } context)
        {
            return result;
        }

        call.HookChanged = true;
        return result with { Output = $"{result.Output}\n\n{context}" };
    }

    private JsonObject ToolHookInput(string hookEvent, ToolCallPart call)
    {
        var input = HookInput(hookEvent);
        input["tool_name"] = call.Tool;
        input["tool_input"] = call.Input.ValueKind == JsonValueKind.Undefined ? new JsonObject() : JsonNode.Parse(call.Input.GetRawText());
        input["tool_use_id"] = call.CallId;
        return input;
    }

    private async Task<Message> CallModelAsync(Totals totals, CancellationToken cancellationToken)
    {
        int attempts = Math.Max(1, _services.Config.App.Retries);
        for (int attempt = 1; ; attempt++)
        {
            var reply = new StreamingReply(this);
            try
            {
                var request = new ChatRequest(Model, ModelConfig, SystemPrompt, Context(), _tools.Definitions, EffectiveEffort, Vision);
                var provider = _services.Providers.For(Model.Provider);
                var timer = new CallTimer();
                await foreach (var e in provider.StreamAsync(request, cancellationToken))
                {
                    if (e is CallFinished finished)
                    {
                        var message = reply.Finish(finished.Finish);
                        RecordUsage(message, finished, timer, totals);
                        return message;
                    }
                    timer.Token();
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
        _contextTokens = usage.PromptTokens + usage.OutputTokens;
        _pendingChars = 0;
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

        if (await PreToolUseAsync(call, cancellationToken) is { } denied)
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
        return await PostToolUseAsync(call, result, cancellationToken);
    }

    private RunLimits EffectiveLimits(RunLimits? overrides) => new()
    {
        MaxWallTime = overrides?.MaxWallTime ?? Agent.Config.Limits.MaxWallTime,
        MaxToolCalls = overrides?.MaxToolCalls ?? Agent.Config.Limits.MaxToolCalls,
        MaxSteps = overrides?.MaxSteps ?? Agent.Config.Limits.MaxSteps,
    };

    /// <summary>Whether the last reply used up the context window: prompt and output together reach it.</summary>
    private bool FilledContextWindow() => ContextWindow is { } window && LastUsage is { } u && u.PromptTokens + u.OutputTokens >= window * 0.99;

    /// <summary>A message the user sent during a run. It joins the conversation as a user message at the next step boundary.</summary>
    public sealed record QueuedMessage(string Text, IReadOnlyList<ToolImage>? Images)
    {
        private static int _lastId;

        /// <summary>Names the message while it waits (<c>q1</c>, <c>q2</c>, ...), so it can be taken back whatever has been taken into the turn since.</summary>
        public string Id { get; } = "q" + Interlocked.Increment(ref _lastId);
    }

    /// <summary>The context is full and compacting didn't help (or was already tried): the run ends with finish <c>context</c>.</summary>
    private sealed class ContextFullException(string message) : Exception(message);

    /// <summary>Builds the assistant message of one call from streamed provider events, saving it as it grows.</summary>
    private sealed class StreamingReply(AgentSession session)
    {
        private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
        private readonly Dictionary<int, (ToolCallPart Part, StringBuilder Args)> _calls = [];
        private Message? _message;
        private DateTime _lastFlush = DateTime.UtcNow;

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
                    if (parts.LastOrDefault() is ReasoningPart { Signature: null, Redacted: null } signed)
                    {
                        signed.Signature = s.Signature;
                    }
                    else
                    {
                        parts.Add(new ReasoningPart { Signature = s.Signature });
                    }

                    break;
                case ReasoningRedacted redacted:
                    parts.Add(new ReasoningPart { Redacted = redacted.Data });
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
                    var call = new ToolCallPart { CallId = b.CallId, Tool = b.Name };
                    parts.Add(call);
                    _calls[b.Index] = (call, new StringBuilder());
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
