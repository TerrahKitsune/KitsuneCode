using System.Text;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Cli.Headless;

/// <summary>
/// <c>kc run</c>: one turn without a UI. The prompt comes on stdin as UTF-8, events go to stdout as JSON lines,
/// diagnostics to stderr. It never waits for anything.
/// </summary>
static class RunCommand
{
    public const string Usage = "Usage: kc run [--agent <name or .json file>] [--model <provider/key>] [--session <id> | --continue] [--cwd <dir>] [--max-wall-time 45m] [--max-tool-calls N] [--max-steps N] [--elicitation decline|cancel] < prompt.txt\n       kc run --cli-interactive [--idle-timeout 30m] [the options above] [< first-prompt.txt]   (stays alive between turns; control it with kc send, answer, cancel and end)";

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
        var stderr = Console.Error;
        RunOptions options;
        try { options = RunOptions.Parse(args); }
        catch (UsageException e)
        {
            stderr.WriteLine($"kc run: {e.Message}");
            stderr.WriteLine(Usage);
            return ExitCode.Usage;
        }

        // A session that stays alive takes its first prompt from stdin if there is one, and otherwise waits for kc send.
        string prompt = "";
        if (!options.Interactive || Console.IsInputRedirected)
        {
            if (!Console.IsInputRedirected) stderr.WriteLine("kc run: reading the prompt from the terminal; end it with Ctrl+Z (Windows) or Ctrl+D, then Enter.");
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            prompt = await stdin.ReadToEndAsync();
        }
        if (!options.Interactive && string.IsNullOrWhiteSpace(prompt))
        {
            stderr.WriteLine("kc run: no prompt on stdin.");
            stderr.WriteLine(Usage);
            return ExitCode.Usage;
        }

        LoadedConfig config;
        try { config = ConfigLoader.Load(paths); config = options.WithAgentFile(config); }
        catch (ConfigException e)
        {
            stderr.WriteLine($"kc run: {e.Message}");
            return ExitCode.Usage;
        }
        if (config.App.Providers.Count == 0)
        {
            stderr.WriteLine($"kc run: {ConfigLoader.NoProvidersMessage}");
            return ExitCode.Usage;
        }

        using var cancel = new CancellationTokenSource();
        if (!options.Interactive) Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

        var sink = new JsonLinesSink(stdout, stderr);
        var events = new EventBroadcaster(sink);
        using var store = new SqliteSessionStore(paths.Database);
        using var http = ProviderFactory.CreateHttpClient();
        var pending = options.Interactive ? new PendingInput() : null;
        var services = SessionWiring.Services(config, store, http, new DenyingPermissionPrompt(), new FixedElicitationAnswer(options.Elicitation), pending: pending, remoteAnswersOnly: pending is not null);

        AgentSession session;
        try
        {
            session = OpenSession(services, events, store, options);
        }
        catch (Exception e) when (e is SessionException or ConfigException)
        {
            stderr.WriteLine($"kc run: {e.Message}");
            return e is ConfigException or SessionLockedException ? ExitCode.Usage : ExitCode.Failure;
        }

        using (session)
        {
            if (options.Title is { Length: > 0 } title && session.Info.Title.Length == 0)
            {
                session.Info.Title = title;
                store.UpdateSession(session.Info);
            }
            // A single provider's model is named after what its server has loaded: the first line names it once the server has answered.
            if (config.App.SingleProviderOf(session.Model.Name) is not null) await session.LoadedModelLookup;
            events.Emit(new SessionStarted(session.Id, session.Agent.Name, session.Model.Name, options.Resume is not null));
            if (options.Interactive)
            {
                Func<bool>? parentAlive = options.Parent is { } parent ? () => SessionLock.IsHeld(paths.SessionLogDir(parent)) : null;
                return await new InteractiveRun(session, events, pending!, options.Limits, options.IdleTimeout, parentAlive).RunAsync(prompt, options.Resume is not null ? "resume" : "startup");
            }
            using var control = StartControl(session, events, cancel);
            // The run waits for SessionStart itself, so a Ctrl+C during the hooks ends as a cancelled run (130).
            var started = session.StartAsync(options.Resume is not null ? "resume" : "startup", cancel.Token);
            _ = started.ContinueWith(hooks => stderr.WriteLine($"kc run: SessionStart hooks failed: {hooks.Exception!.GetBaseException().Message}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var result = await session.RunAsync(prompt, cancel.Token, limits: options.Limits);
            await stdout.FlushAsync();
            return result.ExitCode;
        }
    }

    /// <summary>Opens the control pipe for the run (steering and cancel from other sessions and the CLI); the run never waits for it, and ends it.</summary>
    internal static ControlServer? StartControl(AgentSession session, EventBroadcaster events, CancellationTokenSource cancel)
    {
        var target = new ControlTarget(session, () => true, null,
            (text, _) => session.TryQueueMessage(text) ? Task.FromResult(ControlTarget.Queued) : throw new SessionException("The run is past its last step and can't take the message."),
            _ => { cancel.Cancel(); return Task.FromResult(ControlTarget.Cancelled); },
            exitsOnCancel: true);
        try { return new ControlServer(session.Id, target, events); }
        catch (IOException e)
        {
            session.Notify($"The control pipe could not be opened: {e.Message}");
            return null;
        }
    }

    static AgentSession OpenSession(SessionServices services, IRunEventSink sink, ISessionStore store, RunOptions options)
    {
        if (options.Resume is { } resume)
        {
            string id = resume == RunOptions.Latest
                ? store.ListSessions(options.Cwd).FirstOrDefault()?.Id ?? throw new SessionException($"No session to continue in {options.Cwd}.")
                : resume;
            return AgentSession.Resume(services, sink, id, options.Agent, options.Model, options.Parent);
        }
        if (!Directory.Exists(options.Cwd)) throw new SessionException($"Folder {options.Cwd} does not exist.");
        return AgentSession.Create(services, sink, options.Cwd, options.Agent, options.Model, options.Parent);
    }
}

sealed class RunOptions
{
    public const string Latest = "\0latest";

    public string? Agent { get; private set; }

    /// <summary>When <c>--agent</c> is a file, adds that agent to the config and selects it by name.</summary>
    public LoadedConfig WithAgentFile(LoadedConfig config)
    {
        if (Agent is not { } value || !AgentFile.IsPath(value)) return config;
        config = AgentFile.Add(config, value, out string name);
        Agent = name;
        return config;
    }
    public string? Model { get; private set; }
    /// <summary>A session id, <see cref="Latest"/> for <c>--continue</c>, or null for a new session.</summary>
    public string? Resume { get; private set; }
    public string Cwd { get; private set; } = Directory.GetCurrentDirectory();
    public RunLimits Limits { get; } = new();
    public string Elicitation { get; private set; } = "decline";
    /// <summary>Stay alive between turns and wait for kc send, kc answer and kc end.</summary>
    public bool Interactive { get; private set; }
    /// <summary>The session that started this one with the session tools (an internal option, not in --help): the run ends when that session's process does.</summary>
    public string? Parent { get; private set; }
    /// <summary>The title of a new session (an internal option, for children started with a title).</summary>
    public string? Title { get; private set; }
    public TimeSpan? IdleTimeout { get; private set; }

    public static RunOptions Parse(string[] args)
    {
        var options = new RunOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--agent": options.Agent = Value(); break;
                case "--model": options.Model = Value(); break;
                case "--session":
                    if (options.Resume is not null) throw new UsageException("give --session or --continue, not both.");
                    options.Resume = Value();
                    break;
                case "--continue":
                    if (options.Resume is not null) throw new UsageException("give --session or --continue, not both.");
                    options.Resume = Latest;
                    break;
                case "--cwd": options.Cwd = Path.GetFullPath(Value()); break;
                case "--max-wall-time":
                    options.Limits.MaxWallTime = Duration.TryParse(Value(), out var wall) ? wall : throw new UsageException("--max-wall-time takes a duration such as 45m, 90s or 2h.");
                    break;
                case "--max-tool-calls": options.Limits.MaxToolCalls = Count(Value(), "--max-tool-calls"); break;
                case "--elicitation":
                    options.Elicitation = Value() is var answer && answer is "decline" or "cancel" ? answer : throw new UsageException("--elicitation takes decline or cancel.");
                    break;
                case "--max-steps": options.Limits.MaxSteps = Count(Value(), "--max-steps"); break;
                case "--cli-interactive": options.Interactive = true; break;
                case "--parent": options.Parent = Value(); break;
                case "--title": options.Title = Value(); break;
                case "--idle-timeout":
                    options.IdleTimeout = Duration.TryParse(Value(), out var idle) ? idle : throw new UsageException("--idle-timeout takes a duration such as 30m, 90s or 2h.");
                    break;
                default: throw new UsageException($"unknown argument {args[i]}.");
            }
        }
        if (options.IdleTimeout is not null && !options.Interactive) throw new UsageException("--idle-timeout needs --cli-interactive.");
        if (options.Parent is not null && !options.Interactive) throw new UsageException("--parent needs --cli-interactive.");
        return options;
    }

    static int Count(string text, string flag) =>
        int.TryParse(text, out int n) && n > 0 ? n : throw new UsageException($"{flag} takes a positive whole number.");
}

sealed class UsageException(string message) : Exception(message);
