using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Cli.Commands;

/// <summary><c>kc sessions --live</c>, <c>kc status</c>, <c>kc read</c>, <c>kc send</c>, <c>kc cancel</c> and <c>kc events</c>: the CLI over <see cref="SessionControl"/>.</summary>
static class ControlCommands
{
    public const string Usage = """
        Usage:
          kc sessions --live [--all] [--json]
          kc status <id> [--json]
          kc read <id> [--last N] [--json]
          kc send <id> [text] [--json]     (the text comes from stdin when it is not given)
          kc cancel <id> [--json]
          kc events <id>
        """;

    static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    sealed record Parsed(string Command, List<string> Positionals, bool Json, bool All, int? Last);

    static Parsed Parse(string[] args)
    {
        var positionals = new List<string>();
        bool json = false, all = false;
        int? last = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--all": all = true; break;
                case "--live": break;
                case "--last":
                    last = i + 1 < args.Length && int.TryParse(args[++i], out int n) && n > 0 ? n : throw new UsageException("--last takes a positive whole number.");
                    break;
                default:
                    if (args[i].StartsWith("--") && args[i].Length > 2) throw new UsageException($"unknown argument {args[i]}.");
                    positionals.Add(args[i]);
                    break;
            }
        }
        return new Parsed(args[0], positionals, json, all, last);
    }

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try
        {
            var parsed = Parse(args);
            using var store = new SqliteSessionStore(paths.Database);
            var control = new SessionControl(paths, store);
            return parsed.Command switch
            {
                "sessions" => await ListLiveAsync(control, parsed, stdout, cancel.Token),
                "status" => await StatusAsync(control, Id(parsed), parsed, stdout, cancel.Token),
                "read" => Read(control, Id(parsed), parsed, stdout),
                "send" => await SendAsync(control, Id(parsed), parsed, stdout, cancel.Token),
                "cancel" => await CancelAsync(control, Id(parsed), parsed, stdout, cancel.Token),
                "events" => await EventsAsync(control, Id(parsed), stdout, cancel.Token),
                _ => throw new UsageException($"unknown command {parsed.Command}."),
            };
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine($"kc {args[0]}: {e.Message}");
            Console.Error.WriteLine(Usage);
            return ExitCode.Usage;
        }
        catch (SessionException e)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Failure;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Failure;
        }
    }

    static string Id(Parsed parsed) => parsed.Positionals.Count > 0 ? parsed.Positionals[0] : throw new UsageException("a session id is needed.");

    static void WriteJson(TextWriter stdout, JsonObject json)
    {
        var versioned = new JsonObject { ["formatVersion"] = SessionStatus.FormatVersion };
        foreach (var (name, value) in json)
            if (name != "formatVersion") versioned[name] = value?.DeepClone();
        stdout.WriteLine(versioned.ToJsonString(JsonOptions));
    }

    static async Task<int> ListLiveAsync(SessionControl control, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count > 0) throw new UsageException("sessions --live takes no session id.");
        string? folder = parsed.All ? null : Directory.GetCurrentDirectory();
        var live = await control.ListLiveAsync(folder, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["sessions"] = new JsonArray([.. live.Select(s => (JsonNode)s.ToJson())]) });
            return ExitCode.Ok;
        }
        if (live.Count == 0)
        {
            stdout.WriteLine(folder is null ? "No live sessions." : $"No live sessions in {folder}.");
            return ExitCode.Ok;
        }
        foreach (var s in live)
        {
            string where = folder is null ? $"  {s.Folder}" : "";
            stdout.WriteLine($"{s.Id}  pid {s.Pid}  {s.Agent}/{s.Model}  {s.State}  {Percent(s)}  {(s.Title.Length > 0 ? s.Title : "(untitled)")}{where}");
        }
        return ExitCode.Ok;
    }

    static string Percent(SessionStatus s) => s.ContextPercent is { } p ? $"{p.ToString("0.0", CultureInfo.InvariantCulture)}% ctx" : "- ctx";

    static async Task<int> StatusAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        var status = await control.StatusAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, status.ToJson());
            return ExitCode.Ok;
        }
        stdout.WriteLine($"Session {status.Id}: {status.State}");
        stdout.WriteLine($"  title:    {(status.Title.Length > 0 ? status.Title : "(untitled)")}");
        stdout.WriteLine($"  folder:   {status.Folder}");
        stdout.WriteLine($"  agent:    {status.Agent}/{status.Model}{(status.Effort is { } effort ? $" ({effort})" : "")}");
        stdout.WriteLine($"  live:     {(status.Live ? $"yes (pid {status.Pid})" : "no")}");
        stdout.WriteLine($"  context:  {status.ContextTokens:N0} tokens{(status.ContextWindow is { } window ? $" of {window:N0} ({Percent(status)})" : "")}");
        stdout.WriteLine($"  messages: {status.Messages}{(status.Queued > 0 ? $", {status.Queued} queued" : "")}");
        stdout.WriteLine($"  last use: {status.LastUsedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
        return ExitCode.Ok;
    }

    static int Read(SessionControl control, string id, Parsed parsed, TextWriter stdout)
    {
        if (parsed.Json) stdout.WriteLine(control.ReadJson(id, parsed.Last).ToJsonString(JsonOptions));
        else stdout.Write(TranscriptText.Render(control.Read(id, parsed.Last)));
        return ExitCode.Ok;
    }

    static async Task<int> SendAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        string text;
        if (parsed.Positionals.Count > 1) text = string.Join(' ', parsed.Positionals.Skip(1));
        else if (Console.IsInputRedirected)
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            text = (await stdin.ReadToEndAsync(cancellationToken)).TrimEnd('\r', '\n');
        }
        else throw new UsageException("give the text, or pipe it on stdin.");
        if (string.IsNullOrWhiteSpace(text)) throw new UsageException("the message is empty.");
        string result = await control.SendAsync(id, text, cancellationToken);
        if (parsed.Json) WriteJson(stdout, new JsonObject { ["id"] = id, ["result"] = result });
        else stdout.WriteLine(result == ControlTarget.Queued ? $"Queued for session {id}: it joins the running turn at the next step." : $"Started a turn in session {id}.");
        return ExitCode.Ok;
    }

    static async Task<int> CancelAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        string result = await control.CancelAsync(id, cancellationToken);
        if (parsed.Json) WriteJson(stdout, new JsonObject { ["id"] = id, ["result"] = result });
        else stdout.WriteLine(result == ControlTarget.Cancelled ? $"Cancelled the running turn of session {id}." : $"Session {id} has no turn running.");
        return ExitCode.Ok;
    }

    static async Task<int> EventsAsync(SessionControl control, string id, TextWriter stdout, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var line in control.EventsAsync(id, cancellationToken)) await stdout.WriteLineAsync(line);
            return ExitCode.Ok;
        }
        catch (OperationCanceledException)
        {
            return ExitCode.Cancelled;
        }
    }
}
