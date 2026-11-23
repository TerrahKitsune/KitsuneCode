using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Providers;
using KitsuneCode.Storage.Sqlite;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary><c>kc [--continue | --session &lt;id&gt;] [--agent &lt;name or .json file&gt;]| --session &lt;id&gt;] [--agent &lt;name&gt;] [--model &lt;id&gt;]</c>: the full-screen view.</summary>
static class FullScreen
{
    public const string Usage = "Usage: kc [--continue | --session <id>] [--agent <name or .json file>] [--model <id>] [--driver ansi|windows|dotnet]";

    public static int Run(KitsunePaths paths, string[] args)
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
                    Console.Error.WriteLine($"kc: {arg} needs a value.\n{Usage}");
                    return ExitCode.Usage;
                }
                value = args[++i];
            }
            switch (arg)
            {
                case "--continue": resumeLatest = true; break;
                case "--session": session = value; break;
                case "--agent": agent = value; break;
                case "--model": model = value; break;
                case "--driver": driver = value; break;
                default:
                    Console.Error.WriteLine($"kc: unknown argument {arg}.\n{Usage}");
                    return ExitCode.Usage;
            }
        }

        LoadedConfig config;
        try
        {
            config = ConfigLoader.Load(paths);
            if (agent is { } file && AgentFile.IsPath(file))
            {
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
        store.DeleteAbandonedSessions();
        using var http = ProviderFactory.CreateHttpClient();
        using IApplication app = Application.Create();
        var sink = new UiSink(app);
        var events = new EventBroadcaster(sink);
        var pending = new PendingInput();
        using var host = new SessionHost(SessionWiring.Services(config, store, http, new DialogPermissionPrompt(app), new DialogElicitation(app), interactive: true, questions: new DialogQuestions(new DialogElicitation(app)), pending: pending), events);

        string folder = Directory.GetCurrentDirectory();
        string source = "startup";
        try
        {
            if (resumeLatest) session = store.ListSessions(folder).FirstOrDefault()?.Id ?? throw new SessionException($"No session to continue in {folder}.");
            if (session is not null)
            {
                host.Open(session, agent, model);
                source = "resume";
            }
            else host.OpenNew(folder, agent, model);
        }
        catch (Exception e) when (e is SessionException or ConfigException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return e is ConfigException ? ExitCode.Usage : ExitCode.Failure;
        }

        app.Init(driver);
        using var window = new ChatWindow(app, host, sink);
        host.EnableControl(session => window.ControlTargetFor(session, pending), events);
        window.ShowSession();
        window.Start(source);
        app.Run(window);
        return ExitCode.Ok;
    }
}
