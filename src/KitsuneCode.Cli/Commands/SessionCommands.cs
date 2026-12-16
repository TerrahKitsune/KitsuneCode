using System.Text;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core;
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
internal static class SessionCommands
{
    public const string Usage = """
        Usage:
          kc sessions [--folder <path> | --all] [--json]
          kc sessions delete <id>
          kc sessions move <id> <folder>
          kc projects
          kc projects move <old folder> <new folder>
          kc export <id> [--text] [--out file]
          kc compact <id>
        """;

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        try
        {
            using var store = new SqliteSessionStore(paths.Database);
            if (args is ["sessions", ..] && args.Contains("--json"))
            {
                return ListSessionsJson(paths, store, [.. args.Where(a => a != "--json")]);
            }

            return args switch
            {
                ["sessions"] => ListSessions(paths, store, Directory.GetCurrentDirectory()),
                ["sessions", "--folder", var folder] => ListSessions(paths, store, Path.GetFullPath(folder)),
                ["sessions", "--all"] => ListSessions(paths, store, null),
                ["sessions", "delete", var id] => Delete(paths, store, id),
                ["sessions", "move", var id, var folder] => Move(paths, store, id, folder),
                ["projects"] => ListProjects(store),
                ["projects", "move", var from, var to] => MoveProject(paths, store, from, to),
                ["export", var id, .. var options] when ParseExport(options) is { } export => Export(store, id, export),
                ["compact", var id] => await CompactAsync(paths, store, id),
                _ => UsageError(),
            };
        }
        catch (Exception e) when (e is SessionException or ConfigException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return e is ConfigException or SessionLockedException ? ExitCode.Usage : ExitCode.Failure;
        }
    }

    private static int UsageError()
    {
        Console.Error.WriteLine(Usage);
        return ExitCode.Usage;
    }

    private static int ListSessions(KitsunePaths paths, ISessionStore store, string? folder)
    {
        var sessions = store.ListSessions(folder);
        if (sessions.Count == 0)
        {
            Console.WriteLine(folder is null ? "No sessions." : $"No sessions in {folder}.");
            return ExitCode.Ok;
        }
        foreach (var s in sessions)
        {
            string live = s.LivePid is { } pid && SessionLock.IsHeld(paths.SessionLogDir(s.Id)) ? $"  live (pid {pid})" : string.Empty;
            string goal = s.Goal is { } text ? $"  goal: {TerminalText.Clean(text)}" : string.Empty;
            string next = s.Schedule.Where(e => e.Due is not null).Min(e => e.Due) is { } due ? $"  next: {Timestamps.LocalShort(due)}" : string.Empty;
            string where = folder is null ? $"  {s.Folder}" : string.Empty;
            Console.WriteLine($"{s.Id}  {Timestamps.LocalShort(s.LastUsedAt)}  {s.LastAgent} · {s.LastModel}  {s.MessageCount} msgs  {Size(s.Size)}  {TerminalText.Clean(s.DisplayTitle)}{goal}{next}{where}{live}");
        }
        return ExitCode.Ok;
    }

    private static int ListSessionsJson(KitsunePaths paths, ISessionStore store, string[] args)
    {
        if (args is not (["sessions"] or ["sessions", "--folder", _] or ["sessions", "--all"]))
        {
            return UsageError();
        }

        string? folder = args is ["sessions", "--folder", var path] ? Path.GetFullPath(path) : args is ["sessions"] ? Directory.GetCurrentDirectory() : null;
        ControlCommands.WriteJson(Console.Out, new SessionControl(paths, store).ListJson(folder));
        return ExitCode.Ok;
    }

    private static string Size(long chars) => chars < 1024 ? $"{chars} B" : chars < 1024 * 1024 ? $"{chars / 1024} KB" : $"{chars / (1024 * 1024)} MB";

    private static int Delete(KitsunePaths paths, ISessionStore store, string id)
    {
        var session = new SessionAdmin(paths, store).Delete(id);
        Console.WriteLine($"Deleted session {id} ({TerminalText.Clean(session.DisplayTitle)}).");
        return ExitCode.Ok;
    }

    private static int Move(KitsunePaths paths, ISessionStore store, string id, string folder)
    {
        string target = new SessionAdmin(paths, store).Move(id, folder);
        Console.WriteLine($"Moved session {id} to {target}.");
        return ExitCode.Ok;
    }

    private static int ListProjects(ISessionStore store)
    {
        var projects = store.ListProjects();
        if (projects.Count == 0)
        {
            Console.WriteLine("No sessions.");
        }

        foreach (var p in projects)
        {
            Console.WriteLine($"{p.Folder}  {p.Sessions} sessions  {Timestamps.LocalShort(p.LastUsedAt)}{(Directory.Exists(p.Folder) ? string.Empty : "  missing")}");
        }

        return ExitCode.Ok;
    }

    private static int MoveProject(KitsunePaths paths, ISessionStore store, string from, string to)
    {
        var (moved, target) = new SessionAdmin(paths, store).MoveProject(from, to);
        Console.WriteLine($"Moved {moved} sessions from {Folders.Normalize(from)} to {target}.");
        return ExitCode.Ok;
    }

    /// <summary>The options after the id of <c>kc export</c>: <c>--text</c> and <c>--out &lt;file&gt;</c> in any order; null when there is anything else.</summary>
    private static ExportOptions? ParseExport(string[] options)
    {
        bool text = false;
        string? file = null;
        for (int i = 0; i < options.Length; i++)
        {
            if (options[i] == "--text" && !text)
            {
                text = true;
            }
            else if (options[i] == "--out" && file is null && i + 1 < options.Length)
            {
                file = options[++i];
            }
            else
            {
                return null;
            }
        }

        return new ExportOptions(text, file);
    }

    private static int Export(ISessionStore store, string id, ExportOptions options)
    {
        string document;
        if (options.Text)
        {
            _ = store.GetSession(id) ?? throw new SessionException($"No session {id}.");
            document = TranscriptText.Render(store.Messages(id, subagents: true));
        }
        else
        {
            document = SessionExporter.ExportText(store, id) + "\n";
        }

        if (options.File is null)
        {
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            stdout.Write(options.Text ? TerminalText.Clean(document) : document);
        }
        else
        {
            File.WriteAllText(options.File, document, new UTF8Encoding(false));
            Console.Error.WriteLine($"Exported session {id} to {Path.GetFullPath(options.File)}.");
        }
        return ExitCode.Ok;
    }

    /// <summary>Compacts a stored session now, writing the same JSON-line events as <c>kc run</c>.</summary>
    private static async Task<int> CompactAsync(KitsunePaths paths, ISessionStore store, string id)
    {
        var config = ConfigLoader.Load(paths);
        using var http = ProviderFactory.CreateHttpClient();
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        var sink = new EventBroadcaster(new JsonLinesSink(stdout, Console.Error));
        var services = SessionWiring.Services(config, store, http, new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"));
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        using var session = AgentSession.Resume(services, sink, id, null, null);
        sink.Emit(new SessionStarted(session.Id, session.Agent.Name, session.Model.Name, true));
        try
        {
            bool compacted = await session.CompactAsync("manual", cancel.Token);
            sink.Emit(new RunDone(compacted ? "compacted" : "nothing", ExitCode.Ok, new RunTotals(compacted ? 1 : 0, 0, 0, 0, 0, null, 0)));
            return ExitCode.Ok;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            sink.Emit(new RunDone("cancelled", ExitCode.Cancelled, new RunTotals(0, 0, 0, 0, 0, null, 0)));
            return ExitCode.Cancelled;
        }
        catch (Exception e) when (e is ProviderException or ConfigException or IOException)
        {
            sink.Emit(new RunError(e.Message, false));
            sink.Emit(new RunDone("error", ExitCode.Failure, new RunTotals(1, 0, 0, 0, 0, null, 0)));
            return ExitCode.Failure;
        }
        finally
        {
            await stdout.FlushAsync();
        }
    }

    private sealed record ExportOptions(bool Text, string? File);
}
