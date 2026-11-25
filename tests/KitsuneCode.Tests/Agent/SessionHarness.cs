using System.Runtime.CompilerServices;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Tests.Agent;

/// <summary>A provider that plays back scripted calls and keeps every request.</summary>
sealed class ScriptedProvider : IChatProvider, IProviderFactory, ILoadedModelLookup
{
    readonly Queue<Func<CancellationToken, IAsyncEnumerable<ProviderEvent>>> _calls = new();
    public List<ChatRequest> Requests { get; } = [];
    /// <summary>What the server reports as loaded; null means it doesn't say, and <see cref="LookupFails"/> means it can't be asked.</summary>
    public string? LoadedModel { get; set; }
    /// <summary>What the server reports about images; null means it doesn't say.</summary>
    public bool? LoadedVision { get; set; }
    /// <summary>What the server reports as the context per slot and the slot count; null means it doesn't say.</summary>
    public int? LoadedContext { get; set; }
    public int? LoadedSlots { get; set; }
    public IReadOnlyList<string>? LoadedLevels { get; set; }
    public int? LoadedOutputLimit { get; set; }
    public string? LoadedReasoningFormat { get; set; }
    public bool LookupFails { get; set; }
    public int Lookups { get; private set; }
    /// <summary>When set, the lookup waits for it, like a slow server.</summary>
    public Task? LookupWait { get; set; }

    public async Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false)
    {
        Lookups++;
        if (LookupWait is { } wait) await wait;
        return LookupFails ? throw new HttpRequestException("connection refused") : new LoadedModelInfo(LoadedModel, LoadedVision, LoadedContext, LoadedSlots, LoadedLevels, LoadedOutputLimit, LoadedReasoningFormat);
    }

    /// <summary>The first id the server lists on /models; null means it lists none.</summary>
    public string? ListedModel { get; set; }

    public Task<string?> FirstListedModelAsync(CancellationToken cancellationToken) =>
        LookupFails ? throw new HttpRequestException("connection refused") : Task.FromResult(ListedModel);

    public IChatProvider For(string providerName) => this;

    public ScriptedProvider Reply(params ProviderEvent[] events)
    {
        _calls.Enqueue(ct => Play(events, null, ct));
        return this;
    }

    public ScriptedProvider Text(string text, string finish = "stop") =>
        Reply(new TextChunk(text), new CallFinished(finish, new ProviderUsage(100, 10, 5, null, null, null)));

    public ScriptedProvider ToolCall(string tool, string arguments, string callId = "call-1") =>
        Reply(new ToolCallBegun(0, callId, tool), new ToolCallArguments(0, arguments), new CallFinished("tool_calls", new ProviderUsage(100, 10, 5, null, null, null)));

    /// <summary>Streams <paramref name="events"/>, then fails with <paramref name="error"/>.</summary>
    public ScriptedProvider Fail(Exception error, params ProviderEvent[] events)
    {
        _calls.Enqueue(ct => Play(events, error, ct));
        return this;
    }

    /// <summary>A call that streams one chunk and then waits until it is cancelled.</summary>
    public ScriptedProvider Hang()
    {
        _calls.Enqueue(Hanging);
        return this;
    }

    public IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return _calls.Count > 0 ? _calls.Dequeue()(cancellationToken) : throw new InvalidOperationException("no scripted call left");
    }

    static async IAsyncEnumerable<ProviderEvent> Play(ProviderEvent[] events, Exception? error, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return e;
        }
        if (error is not null) throw error;
    }

    static async IAsyncEnumerable<ProviderEvent> Hanging([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TextChunk("working");
        await Task.Delay(Timeout.Infinite, ct);
    }
}

sealed class RecordingSink : IRunEventSink
{
    public List<RunEvent> Events { get; } = [];
    public void Emit(RunEvent e) { lock (Events) Events.Add(e); }
    public IEnumerable<T> Of<T>() { lock (Events) return [.. Events.OfType<T>()]; }
}

/// <summary>A config folder, store and scripted provider in a temp folder.</summary>
sealed class SessionHarness : IDisposable
{
    readonly TempDir _dir = new();
    public KitsunePaths Paths { get; }
    public SqliteSessionStore Store { get; }
    public ScriptedProvider Provider { get; } = new();
    public RecordingSink Sink { get; } = new();
    public string Folder { get; }
    public List<TimeSpan> Delays { get; } = [];
    public List<ITool> Tools { get; } = [];
    public Func<AgentProfile, AgentSession, ToolBox>? ToolBoxFactory { get; set; }
    /// <summary>Like the full-screen view; headless leaves it off.</summary>
    public bool GenerateTitles { get; set; }
    /// <summary>Starts the children of the session tools; without one a session has no <see cref="AgentSession.Children"/>.</summary>
    public KitsuneCode.Core.Sessions.IChildLauncher? ChildLauncher { get; set; }

    /// <summary>Adds a model entry (<c>{ "id": … }</c>, no provider field) to the harness's llama provider file.</summary>
    public static void AddModel(KitsunePaths paths, string key, string json) =>
        EditLlama(paths, text => text.Replace("\"models\": {", $"\"models\": {{ \"{key}\": {json},"));

    /// <summary>Changes the text of the harness's llama provider file (the connection and the <c>local</c> model).</summary>
    public static void EditLlama(KitsunePaths paths, Func<string, string> edit)
    {
        string file = Path.Combine(paths.ProvidersDir, "llama.json");
        File.WriteAllText(file, edit(File.ReadAllText(file)));
    }

    /// <summary>Writes another provider file.</summary>
    public static void AddProviderFile(KitsunePaths paths, string name, string json) =>
        File.WriteAllText(Path.Combine(paths.ProvidersDir, name + ".json"), json);

    public SessionHarness(Action<KitsunePaths>? configure = null)
    {
        Paths = new KitsunePaths(_dir.Combine("config"));
        FirstRunSetup.Ensure(Paths, () => OperatingSystem.IsWindows() ? new ShellConfig { Kind = ShellKind.Bash, Path = @"C:\Program Files\Git\bin\bash.exe" } : ShellDetector.Detect());
        // Providers and models live in providers\. The context window is configured: most tests want one.
        const string Llama = """
            {
              "connection": { "type": "openai", "baseUrl": "http://127.0.0.1:1/v1" },
              "models": { "local": { "id": "local", "contextWindow": 131072, "maxOutputTokens": 32768,
                "preserveReasoning": "currentTurn", "thinkTags": false, "reasoningLevels": ["low", "medium", "high"], "reasoningEffort": "low" } }
            }
            """;
        Directory.CreateDirectory(Paths.ProvidersDir);
        File.WriteAllText(Path.Combine(Paths.ProvidersDir, "llama.json"), Llama);
        string first = File.ReadAllText(Paths.ConfigFile);
        File.WriteAllText(Paths.ConfigFile, first.Replace("\"defaults\": { \"agent\": \"build\",", "\"defaults\": { \"agent\": \"build\", \"model\": \"llama/local\","));
        configure?.Invoke(Paths);
        Store = new SqliteSessionStore(Paths.Database);
        Folder = _dir.Combine("work");
        Directory.CreateDirectory(Folder);
    }

    public string Dir => _dir.Path;

    public SessionServices Services() => new()
    {
        Config = ConfigLoader.Load(Paths),
        Store = Store,
        Providers = Provider,
        GenerateTitles = GenerateTitles,
        ChildLauncher = ChildLauncher,
        Tools = ToolBoxFactory ?? ((_, _) => new ToolBox(Tools)),
        Delay = (delay, _) => { Delays.Add(delay); return Task.CompletedTask; },
    };

    public AgentSession NewSession(string? agent = null, string? model = null) =>
        AgentSession.Create(Services(), Sink, Folder, agent, model);

    public void Dispose()
    {
        Store.Dispose();
        _dir.Dispose();
    }
}
