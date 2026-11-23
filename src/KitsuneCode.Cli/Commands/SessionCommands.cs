using System.Globalization;
using System.Text;
using System.Text.Json;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Cli.Commands;

/// <summary><c>kc sessions</c>, <c>kc projects</c>, <c>kc export</c> and <c>kc compact</c>.</summary>
static class SessionCommands
{
    public const string Usage = """
        Usage:
          kc sessions [--folder <path> | --all] [--json]
          kc sessions delete <id>
          kc sessions move <id> <folder>
          kc projects
          kc projects move <old folder> <new folder>
          kc export <id> [--out file.json]
          kc compact <id>
        """;

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        try
        {
            using var store = new SqliteSessionStore(paths.Database);
            if (args is ["sessions", ..] && args.Contains("--json"))
                return ListSessionsJson(paths, store, [.. args.Where(a => a != "--json")]);
            return args switch
            {
                ["sessions"] => ListSessions(paths, store, Directory.GetCurrentDirectory()),
                ["sessions", "--folder", var folder] => ListSessions(paths, store, Path.GetFullPath(folder)),
                ["sessions", "--all"] => ListSessions(paths, store, null),
                ["sessions", "delete", var id] => Delete(paths, store, id),
                ["sessions", "move", var id, var folder] => Move(paths, store, id, folder),
                ["projects"] => ListProjects(store),
                ["projects", "move", var from, var to] => MoveProject(paths, store, from, to),
                ["export", var id] => Export(store, id, null),
                ["export", var id, "--out", var file] => Export(store, id, file),
                ["compact", var id] => await CompactAsync(paths, store, id),
                _ => UsageError(),
            };
        }
        catch (Exception e) when (e is SessionException or ConfigException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return e is ConfigException ? ExitCode.Usage : ExitCode.Failure;
        }
    }

    static int UsageError()
    {
        Console.Error.WriteLine(Usage);
        return ExitCode.Usage;
    }

    static string When(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    static int ListSessions(KitsunePaths paths, ISessionStore store, string? folder)
    {
        var sessions = store.ListSessions(folder);
        if (sessions.Count == 0)
        {
            Console.WriteLine(folder is null ? "No sessions." : $"No sessions in {folder}.");
            return ExitCode.Ok;
        }
        foreach (var s in sessions)
        {
            string live = s.LivePid is { } pid && SessionLock.IsHeld(paths.SessionLogDir(s.Id)) ? $"  live (pid {pid})" : "";
            string where = folder is null ? $"  {s.Folder}" : "";
            Console.WriteLine($"{s.Id}  {When(s.LastUsedAt)}  {s.LastAgent}/{s.LastModel}  {s.MessageCount} msgs  {Size(s.Size)}  {s.DisplayTitle}{where}{live}");
        }
        return ExitCode.Ok;
    }

    static int ListSessionsJson(KitsunePaths paths, ISessionStore store, string[] args)
    {
        if (args is not (["sessions"] or ["sessions", "--folder", _] or ["sessions", "--all"])) return UsageError();
        string? folder = args is ["sessions", "--folder", var path] ? Path.GetFullPath(path) : args is ["sessions"] ? Directory.GetCurrentDirectory() : null;
        var json = new System.Text.Json.Nodes.JsonObject { ["formatVersion"] = SessionStatus.FormatVersion };
        foreach (var (name, value) in new SessionControl(paths, store).ListJson(folder)) json[name] = value?.DeepClone();
        Console.WriteLine(json.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return ExitCode.Ok;
    }

    static string Size(long chars) => chars < 1024 ? $"{chars} B" : chars < 1024 * 1024 ? $"{chars / 1024} KB" : $"{chars / (1024 * 1024)} MB";

    static SessionInfo Get(ISessionStore store, string id) => store.GetSession(id) ?? throw new SessionException($"No session {id}.");

    static void RefuseIfOpen(KitsunePaths paths, ISessionStore store, string id)
    {
        if (SessionLock.Refusal(paths, store, id) is { } refusal) throw new SessionLockedException(refusal);
    }

    static int Delete(KitsunePaths paths, ISessionStore store, string id)
    {
        var session = Get(store, id);
        RefuseIfOpen(paths, store, id);
        store.DeleteSession(id);
        Console.WriteLine($"Deleted session {id} ({session.DisplayTitle}).");
        return ExitCode.Ok;
    }

    static int Move(KitsunePaths paths, ISessionStore store, string id, string folder)
    {
        var session = Get(store, id);
        RefuseIfOpen(paths, store, id);
        session.Folder = Folders.Normalize(folder);
        if (!Directory.Exists(session.Folder)) throw new SessionException($"Folder {session.Folder} does not exist.");
        store.UpdateSession(session);
        Console.WriteLine($"Moved session {id} to {session.Folder}.");
        return ExitCode.Ok;
    }

    static int ListProjects(ISessionStore store)
    {
        var projects = store.ListProjects();
        if (projects.Count == 0) Console.WriteLine("No sessions.");
        foreach (var p in projects)
            Console.WriteLine($"{p.Folder}  {p.Sessions} sessions  {When(p.LastUsedAt)}{(Directory.Exists(p.Folder) ? "" : "  missing")}");
        return ExitCode.Ok;
    }

    static int MoveProject(KitsunePaths paths, ISessionStore store, string from, string to)
    {
        string target = Folders.Normalize(to);
        if (!Directory.Exists(target)) throw new SessionException($"Folder {target} does not exist.");
        foreach (var session in store.ListSessions(from)) RefuseIfOpen(paths, store, session.Id);
        int moved = store.MoveFolder(from, target);
        Console.WriteLine($"Moved {moved} sessions from {Folders.Normalize(from)} to {target}.");
        return ExitCode.Ok;
    }

    static int Export(ISessionStore store, string id, string? file)
    {
        var json = SessionExporter.Export(store, id).ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        if (file is null)
        {
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            stdout.WriteLine(json);
        }
        else
        {
            File.WriteAllText(file, json + "\n", new UTF8Encoding(false));
            Console.Error.WriteLine($"Exported session {id} to {Path.GetFullPath(file)}.");
        }
        return ExitCode.Ok;
    }

    /// <summary>Compacts a stored session now, writing the same JSON-line events as <c>kc run</c>.</summary>
    static async Task<int> CompactAsync(KitsunePaths paths, ISessionStore store, string id)
    {
        var config = ConfigLoader.Load(paths);
        using var http = ProviderFactory.CreateHttpClient();
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        var sink = new JsonLinesSink(stdout, Console.Error);
        var services = SessionWiring.Services(config, store, http, new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"));
        using var session = AgentSession.Resume(services, sink, id, null, null);
        sink.Emit(new SessionStarted(session.Id, session.Agent.Name, session.Model.Name, true));
        try
        {
            bool compacted = await session.CompactAsync("manual", CancellationToken.None);
            sink.Emit(new RunDone(compacted ? "compacted" : "nothing", ExitCode.Ok, new RunTotals(compacted ? 1 : 0, 0, 0, 0, 0, null, 0)));
            return ExitCode.Ok;
        }
        catch (ProviderException e)
        {
            sink.Emit(new RunError(e.Message, false));
            sink.Emit(new RunDone("error", ExitCode.Failure, new RunTotals(1, 0, 0, 0, 0, null, 0)));
            return ExitCode.Failure;
        }
        finally { await stdout.FlushAsync(); }
    }
}
