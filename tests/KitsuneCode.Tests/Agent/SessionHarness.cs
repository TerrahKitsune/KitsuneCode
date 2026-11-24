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
    public bool LookupFails { get; set; }
    public int Lookups { get; private set; }
    /// <summary>When set, the lookup waits for it, like a slow server.</summary>
    public Task? LookupWait { get; set; }

    public async Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false)
    {
        Lookups++;
        if (LookupWait is { } wait) await wait;
        return LookupFails ? throw new HttpRequestException("connection refused") : new LoadedModelInfo(LoadedModel, LoadedVision, LoadedContext, LoadedSlots);
    }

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
    public ScriptedProvider Fail(ProviderException error, params ProviderEvent[] events)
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

    static async IAsyncEnumerable<ProviderEvent> Play(ProviderEvent[] events, ProviderException? error, [EnumeratorCancellation] CancellationToken ct)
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

    public SessionHarness(Action<KitsunePaths>? configure = null)
    {
        Paths = new KitsunePaths(_dir.Combine("config"));
        FirstRunSetup.Ensure(Paths, () => OperatingSystem.IsWindows() ? new ShellConfig { Kind = ShellKind.Bash, Path = @"C:\Program Files\Git\bin\bash.exe" } : ShellDetector.Detect());
        // Providers and models live in providers\ now; the tests write them where every config used to have them, in config.json, and the
        // one-time move (ConfigLoader.Load) puts them in place, so it runs under all of them. The context window is configured: most tests want one.
        const string Legacy = """
            "providers": { "llama": { "type": "openai", "baseUrl": "http://127.0.0.1:9931/v1", "apiKey": "{file:C:/AI/llama/api-key.txt}" } },
            "models": { "local": { "provider": "llama", "id": "local", "contextWindow": 131072, "maxOutputTokens": 32768,
              "preserveReasoning": "currentTurn", "thinkTags": false, "reasoningLevels": ["low", "medium", "high"], "reasoningEffort": "low" } },
            """;
        string first = File.ReadAllText(Paths.ConfigFile);
        File.WriteAllText(Paths.ConfigFile, first.Insert(first.IndexOf('{') + 1, Legacy).Replace("\"defaults\": { \"agent\": \"build\",", "\"defaults\": { \"agent\": \"build\", \"model\": \"local\","));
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
