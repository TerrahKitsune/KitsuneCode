using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Providers;
using KitsuneCode.Storage.Sqlite;
using Terminal.Gui.App;

namespace KitsuneCode.Cli.Ui;

/// <summary><c>kc [--continue | --session &lt;id&gt;] [--agent &lt;name&gt;] [--model &lt;id&gt;]</c>: the full-screen view.</summary>
static class FullScreen
{
    public const string Usage = "Usage: kc [--continue | --session <id>] [--agent <name>] [--model <id>] [--driver ansi|windows|dotnet]";

    public static int Run(KitsunePaths paths, string[] args)
    {
        string? session = null, agent = null, model = null, driver = null;
        bool resumeLatest = false;
        for (int i = 0; i < args.Length; i++)
        {
            string? Value() => i + 1 < args.Length ? args[++i] : null;
            switch (args[i])
            {
                case "--continue": resumeLatest = true; break;
                case "--session": session = Value(); break;
                case "--agent": agent = Value(); break;
                case "--model": model = Value(); break;
                case "--driver": driver = Value(); break;
                default:
                    Console.Error.WriteLine($"kc: unknown argument {args[i]}.\n{Usage}");
                    return ExitCode.Usage;
            }
        }

        LoadedConfig config;
        try { config = ConfigLoader.Load(paths); }
        catch (ConfigException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Usage;
        }

        using var store = new SqliteSessionStore(paths.Database);
        using var http = ProviderFactory.CreateHttpClient();
        using IApplication app = Application.Create();
        var sink = new UiSink(app);
        using var host = new SessionHost(SessionWiring.Services(config, store, http, new DialogPermissionPrompt(app), new DialogElicitation(app)), sink);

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
        window.ShowSession();
        window.Start(source);
        app.Run(window);
        return ExitCode.Ok;
    }
}
