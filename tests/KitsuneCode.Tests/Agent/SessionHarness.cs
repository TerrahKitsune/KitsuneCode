using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Tests.Agent;

/// <summary>A config folder, store and scripted provider in a temp folder.</summary>
internal sealed class SessionHarness : IDisposable
{
    private readonly TempDir _dir = new();

    // A session host moves the process into the session's folder, and Linux lets that folder be deleted under it.
    // The test binary's folder always exists, which the current folder does not while tests run in parallel.
    private readonly string _processFolder = AppContext.BaseDirectory;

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

    public KitsunePaths Paths { get; }
    public SqliteSessionStore Store { get; }
    public ScriptedProvider Provider { get; } = new();
    public RecordingSink Sink { get; } = new();
    public string Folder { get; }
    public List<TimeSpan> Delays { get; } = [];

    /// <summary>What a wait does when the session waits (retries, backoff); null returns at once, with the wait recorded in <see cref="Delays"/>.</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayHook { get; set; }
    public List<ITool> Tools { get; } = [];
    public Func<AgentProfile, AgentSession, ToolBox>? ToolBoxFactory { get; set; }

    /// <summary>Like the full-screen view; headless leaves it off.</summary>
    public bool GenerateTitles { get; set; }

    /// <summary>Starts the children of the session tools; without one a session has no <see cref="AgentSession.Children"/>.</summary>
    public KitsuneCode.Core.Sessions.IChildLauncher? ChildLauncher { get; set; }

    /// <summary>Stands in for the window's browser when an MCP server asks for a sign-in; null, as headless, signs in nowhere.</summary>
    public KitsuneCode.Core.Mcp.IMcpSignIn? McpSignIn { get; set; }

    /// <summary>The clock of the sessions' schedules.</summary>
    public FakeTime Time { get; } = new();

    /// <summary>Like the window and <c>kc run --cli-interactive</c>, which fire scheduled turns; headless leaves it off.</summary>
    public bool RunsScheduledTurns { get; set; }

    public string Dir => _dir.Path;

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

    public SessionServices Services() => new()
    {
        Config = ConfigLoader.Load(Paths),
        Store = Store,
        Providers = Provider,
        GenerateTitles = GenerateTitles,
        ChildLauncher = ChildLauncher,
        McpSignIn = McpSignIn,
        Time = Time,
        RunsScheduledTurns = RunsScheduledTurns,
        Tools = ToolBoxFactory ?? ((_, _) => new ToolBox(Tools)),
        Delay = (delay, token) =>
        {
            Delays.Add(delay);
            return DelayHook?.Invoke(delay, token) ?? Task.CompletedTask;
        },
    };

    public AgentSession NewSession(string? agent = null, string? model = null) =>
        AgentSession.Create(Services(), Sink, Folder, agent, model);

    public void Dispose()
    {
        Store.Dispose();
        Directory.SetCurrentDirectory(_processFolder);
        _dir.Dispose();
    }
}
