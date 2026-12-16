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
internal static class RunCommand
{
    public const string Usage = "Usage: kc run [--agent <name or .json file>] [--model <provider/key>] [--session <id> | --continue] [--cwd <dir>] [--max-wall-time 45m] [--max-tool-calls N] [--max-steps N] [--elicitation decline|cancel] < prompt.txt\n       kc run --cli-interactive [--idle-timeout 30m] [the options above] [< first-prompt.txt]   (stays alive between turns; control it with kc send, answer, cancel and end)";

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
        var stderr = Console.Error;
        RunOptions options;
        try
        {
            options = RunOptions.Parse(args);
        }
        catch (UsageException e)
        {
            stderr.WriteLine($"kc run: {e.Message}");
            stderr.WriteLine(Usage);
            return ExitCode.Usage;
        }

        string prompt = string.Empty;
        if (!options.Interactive)
        {
            if (!Console.IsInputRedirected)
            {
                stderr.WriteLine("kc run: reading the prompt from the terminal; end it with Ctrl+Z (Windows) or Ctrl+D, then Enter.");
            }

            prompt = ReadStdin();
            if (string.IsNullOrWhiteSpace(prompt))
            {
                stderr.WriteLine("kc run: no prompt on stdin.");
                stderr.WriteLine(Usage);
                return ExitCode.Usage;
            }
        }

        LoadedConfig config;
        try
        {
            config = ConfigLoader.Load(paths);
            config = options.WithAgentFile(config);
        }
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
        if (!options.Interactive)
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancel.Cancel();
            };
        }

        var sink = new JsonLinesSink(stdout, stderr);
        var events = new EventBroadcaster(sink);
        using var store = new SqliteSessionStore(paths.Database);
        using var http = ProviderFactory.CreateHttpClient();
        var pending = options.Interactive ? new PendingInput() : null;
        var services = SessionWiring.Services(config, store, http, new DenyingPermissionPrompt(), new FixedElicitationAnswer(options.Elicitation), pending: pending, remoteAnswersOnly: pending is not null, runsScheduledTurns: options.Interactive);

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
            if (config.App.SingleProviderOf(session.Model.Name) is not null)
            {
                await session.LoadedModelLookup;
            }

            var sessionStarted = new SessionStarted(session.Id, session.Agent.Name, session.Model.Name, options.Resume is not null);
            if (options.Interactive)
            {
                Func<bool>? parentAlive = options.Parent is { } parent ? () => SessionLock.IsHeld(paths.SessionLogDir(parent)) : null;
                using var run = new InteractiveRun(session, events, pending!, options.Limits, options.IdleTimeout, parentAlive);
                events.Emit(sessionStarted);

                // A session that stays alive takes its first prompt from stdin if there is one, and otherwise waits for kc send. Whoever started it
                // may hold stdin open, so the session is up before stdin has ended; a console read blocks, hence the thread of its own.
                var firstPrompt = Console.IsInputRedirected ? Task.Run(ReadStdin) : Task.FromResult(string.Empty);
                return await run.RunAsync(firstPrompt, options.Resume is not null ? "resume" : "startup");
            }
            events.Emit(sessionStarted);
            using var control = StartControl(session, events, cancel);

            // The run waits for SessionStart itself, so a Ctrl+C during the hooks ends as a cancelled run (130).
            var started = session.StartAsync(options.Resume is not null ? "resume" : "startup", cancel.Token);
            _ = started.ContinueWith(
                hooks => stderr.WriteLine($"kc run: SessionStart hooks failed: {hooks.Exception!.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            var result = await session.RunAsync(prompt, cancel.Token, limits: options.Limits);
            await stdout.FlushAsync();
            return result.ExitCode;
        }
    }

    /// <summary>Opens the control pipe for the run (steering and cancel from other sessions and the CLI); the run never waits for it, and ends it.</summary>
    internal static ControlServer? StartControl(AgentSession session, EventBroadcaster events, CancellationTokenSource cancel)
    {
        var target = new ControlTarget(
            session,
            () => true,
            null,
            (text, _) => session.TryQueueMessage(text) ? Task.FromResult(ControlTarget.Queued) : throw new SessionException("The run is past its last step and can't take the message."),
            _ =>
            {
                cancel.Cancel();
                return Task.FromResult(ControlTarget.Cancelled);
            },
            exitsOnCancel: true,
            sendWithImages: (text, images, _) => session.TryQueueMessage(text, images) ? Task.FromResult(ControlTarget.Queued) : throw new SessionException("The run is past its last step and can't take the message."));
        try
        {
            return new ControlServer(session.Id, target, events);
        }
        catch (IOException e)
        {
            session.Notify($"The control pipe could not be opened: {e.Message}");
            return null;
        }
    }

    private static string ReadStdin()
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        return stdin.ReadToEnd();
    }

    private static AgentSession OpenSession(SessionServices services, IRunEventSink sink, ISessionStore store, RunOptions options)
    {
        if (options.Resume is { } resume)
        {
            string id = resume == RunOptions.Latest
                ? store.ListSessions(options.Cwd).FirstOrDefault()?.Id ?? throw new SessionException($"No session to continue in {options.Cwd}.")
                : resume;
            return AgentSession.Resume(services, sink, id, options.Agent, options.Model, options.Parent);
        }
        if (!Directory.Exists(options.Cwd))
        {
            throw new SessionException($"Folder {options.Cwd} does not exist.");
        }

        return AgentSession.Create(services, sink, options.Cwd, options.Agent, options.Model, options.Parent);
    }
}
