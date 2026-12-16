using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Providers;
using KitsuneCode.Storage.Sqlite;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary><c>kc [--continue | --session &lt;id&gt;] [--agent &lt;name or .json file&gt;] [--model &lt;id&gt;]</c>: the full-screen view.</summary>
internal static class FullScreen
{
    public const string Usage = "Usage: kc [--continue | --session <id>] [--agent <name or .json file>] [--model <provider/key>] [--driver ansi|windows|dotnet]";

    public static int Run(KitsunePaths paths, string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}\n{Usage}");
            return ExitCode.Usage;
        }
        var (session, agent, model, driver, resumeLatest) = options;

        LoadedConfig config;
        string? agentFile = null;
        try
        {
            config = ConfigLoader.Load(paths);
            if (agent is { } file && AgentFile.IsPath(file))
            {
                agentFile = file;
                config = AgentFile.Add(config, file, out string name);
                agent = name;
            }
        }
        catch (ConfigException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Usage;
        }

        using var store = new SqliteSessionStore(paths.Database);
        new Core.Storage.SessionAdmin(paths, store).DeleteAbandoned();
        using var http = ProviderFactory.CreateHttpClient();
        using IApplication app = Application.Create();
        bool initialized = false;
        if (!config.App.AvailableModels.Any())
        {
            // No provider or model yet: the window starts by walking through adding one, then carries on with the config it wrote.
            app.Init(driver);
            initialized = true;
            var dialogs = new ProviderDialogs(app, paths, http, text => Dialogs.Choose(app, "KitsuneCode", text, "OK"), () => { });
            if (!dialogs.Bootstrap())
            {
                Console.Error.WriteLine($"kc: {ConfigLoader.NoProvidersMessage}");
                return ExitCode.Usage;
            }
            try
            {
                config = ConfigLoader.Load(paths);
                if (agentFile is not null)
                {
                    config = AgentFile.Add(config, agentFile, out _);
                }
            }
            catch (ConfigException e)
            {
                Console.Error.WriteLine($"kc: {e.Message}");
                return ExitCode.Usage;
            }
        }
        var sink = new UiSink(app);
        var events = new EventBroadcaster(sink);
        var pending = new PendingInput();
        using var host = new SessionHost(SessionWiring.Services(config, store, http, new DialogPermissionPrompt(app), new DialogElicitation(app), generateTitles: true, questions: new DialogQuestions(app), pending: pending, signIn: new BrowserSignIn(events), runsScheduledTurns: true), events) { Http = http };

        string folder = Directory.GetCurrentDirectory();
        string source = "startup";
        try
        {
            if (resumeLatest)
            {
                session = store.ListSessions(folder).FirstOrDefault()?.Id ?? throw new SessionException($"No session to continue in {folder}.");
            }

            if (session is not null)
            {
                host.Open(session, agent, model);
                source = "resume";
            }
            else
            {
                host.OpenNew(folder, agent, model);
            }
        }
        catch (Exception e) when (e is SessionException or ConfigException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return e is ConfigException or Core.Storage.SessionLockedException ? ExitCode.Usage : ExitCode.Failure;
        }

        if (!initialized)
        {
            app.Init(driver);
        }

        using var window = new ChatWindow(app, host, sink);
        host.EnableControl(session => window.ControlTargetFor(session, pending), events);
        window.ShowSession();
        window.Start(source);
        app.Run(window);
        return ExitCode.Ok;
    }

    /// <summary>What the command line asked for. Throws <see cref="UsageException"/> for a bad one.</summary>
    internal sealed record Options(string? Session, string? Agent, string? Model, string? Driver, bool ResumeLatest)
    {
        public static Options Parse(string[] args)
        {
            string? session = null, agent = null, model = null, driver = null;
            bool resumeLatest = false;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string? value = null;
                if (arg is "--session" or "--agent" or "--model" or "--driver")
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--"))
                    {
                        throw new UsageException($"{arg} needs a value.");
                    }

                    value = args[++i];
                }
                switch (arg)
                {
                    case "--continue":
                        resumeLatest = true;
                        break;
                    case "--session":
                        session = value;
                        break;
                    case "--agent":
                        agent = value;
                        break;
                    case "--model":
                        model = value;
                        break;
                    case "--driver":
                        driver = value;
                        break;
                    default: throw new UsageException($"unknown argument {arg}.");
                }
            }
            if (resumeLatest && session is not null)
            {
                throw new UsageException("give --session or --continue, not both.");
            }

            return new Options(session, agent, model, driver, resumeLatest);
        }
    }
}
