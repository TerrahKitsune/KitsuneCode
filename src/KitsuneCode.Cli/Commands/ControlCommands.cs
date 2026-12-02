using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Storage;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Cli.Commands;

/// <summary>The commands that see and work running sessions: the CLI over <see cref="SessionControl"/>.</summary>
internal static class ControlCommands
{
    public const string Usage = """
        Usage:
          kc sessions --live [--all] [--json]
          kc status <id> [--json]
          kc read <id> [--last N] [--subagents] [--json]
          kc stats <id> [--json]
          kc send <id> [text] [--wait [--timeout 10m] [--quiet]] [--json]     (the text comes from stdin when it is not given; after -- it is all text)
          kc wait <id> [--timeout 10m] [--quiet | --json]
          kc pending <id> [--json]
          kc answer <id> <pending id> allow | always | deny
          kc answer <id> <pending id> decline | cancel | '{"field":"value"}'     (elicitation; JSON may come from stdin)
          kc answer <id> <pending id> <value per question> | decline            (question: option label, other:<text>, a|b for several)
          kc agent <id> <name> | kc model <id> <provider/key> | kc effort <id> <level>   (between turns)
          kc command <id> <command> [argument] [--json]                           (a console command of the session: title, undo, compact, ...)
          kc cancel <id> [--json]
          kc end <id> [--json]                                                   (a kc run --cli-interactive session)
          kc events <id>
        """;

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(KitsunePaths paths, string[] args)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        try
        {
            var parsed = Parse(args);
            if (parsed.Command is "answer" or "agent" or "model" or "effort" or "command" && ToolProcess.IsToolProcess)
            {
                throw new SessionException($"kc {parsed.Command} is the user's: a process a tool started can't answer prompts or change the session.");
            }

            using var store = new SqliteSessionStore(paths.Database);
            var control = new SessionControl(paths, store);
            var token = cancel.Token;
            return parsed.Command switch
            {
                "sessions" => await ListLiveAsync(control, parsed, stdout, token),
                "status" => await StatusAsync(control, Id(parsed), parsed, stdout, token),
                "read" => Read(control, Id(parsed), parsed, stdout),
                "stats" => Stats(control, Id(parsed), parsed, stdout),
                "send" => await SendAsync(control, Id(parsed), parsed, stdout, token),
                "wait" => await WaitAsync(control, Id(parsed), parsed, stdout, token),
                "pending" => await PendingAsync(control, Id(parsed), parsed, stdout, token),
                "answer" => await AnswerAsync(control, Id(parsed), parsed, stdout, token),
                "agent" or "model" or "effort" => await SwitchAsync(control, Id(parsed), parsed, stdout, token),
                "command" => await CommandAsync(control, Id(parsed), parsed, stdout, token),
                "cancel" => await CancelAsync(control, Id(parsed), parsed, stdout, token),
                "end" => await EndAsync(control, Id(parsed), parsed, stdout, token),
                "events" => await EventsAsync(control, Id(parsed), stdout, token),
                _ => throw new UsageException($"unknown command {parsed.Command}."),
            };
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine($"kc {args[0]}: {e.Message}");
            Console.Error.WriteLine(Usage);
            return ExitCode.Usage;
        }
        catch (Exception e) when (e is SessionException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"kc: {e.Message}");
            return ExitCode.Failure;
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C stops waiting; the session is not touched.
            return ExitCode.Cancelled;
        }
    }

    internal static Parsed Parse(string[] args)
    {
        var positionals = new List<string>();
        bool json = false, all = false, wait = false, quiet = false, subagents = false;
        int? last = null;
        TimeSpan? timeout = null;
        string? jsonValue = null;
        for (int i = 1; i < args.Length; i++)
        {
            // After a bare -- that follows the session id everything is text, so a message can start with -- or hold --json; a later -- is part of the message.
            if (args[i] == "--" && positionals.Count <= 1)
            {
                positionals.AddRange(args[(i + 1)..]);
                break;
            }
            switch (args[i])
            {
                case "--json":
                    // For kc answer, --json '{…}' is the elicitation's answer; elsewhere it asks for JSON output.
                    if (args[0] == "answer" && i + 1 < args.Length && args[i + 1].TrimStart().StartsWith('{'))
                    {
                        jsonValue = args[++i];
                    }
                    else
                    {
                        json = true;
                    }

                    break;
                case "--all":
                    all = true;
                    break;
                case "--live": break;
                case "--wait":
                    wait = true;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                case "--subagents":
                    subagents = true;
                    break;
                case "--timeout":
                    timeout = i + 1 < args.Length && Duration.TryParse(args[++i], out var t) ? t : throw new UsageException("--timeout takes a duration such as 90s, 10m or 2h.");
                    break;
                case "--last":
                    last = i + 1 < args.Length && int.TryParse(args[++i], out int n) && n > 0 ? n : throw new UsageException("--last takes a positive whole number.");
                    break;
                default:
                    if (args[i].StartsWith("--") && args[i].Length > 2)
                    {
                        throw new UsageException($"unknown argument {args[i]}.");
                    }

                    positionals.Add(args[i]);
                    break;
            }
        }
        if (quiet && json)
        {
            throw new UsageException("--quiet and --json exclude each other.");
        }

        return new Parsed(args[0], positionals, json, all, last, wait, timeout, jsonValue, quiet, subagents);
    }

    internal static void WriteJson(TextWriter stdout, JsonObject json)
    {
        var versioned = new JsonObject { ["formatVersion"] = SessionStatus.FormatVersion };
        foreach (var (name, value) in json)
            if (name != "formatVersion")
            {
                versioned[name] = value?.DeepClone();
            }

        stdout.WriteLine(versioned.ToJsonString(JsonOptions));
    }

    internal static string LiveRow(SessionStatus s, string where) =>
        $"{s.Id}  pid {s.Pid}  {s.Agent} · {s.Model}  {s.State}  {Percent(s)}  {TerminalText.Clean(SessionInfo.Display(s.Title))}{where}";

    internal static void PrintStatus(TextWriter stdout, SessionStatus status)
    {
        stdout.WriteLine($"Session {status.Id}: {status.State}");
        stdout.WriteLine($"  title:    {TerminalText.Clean(SessionInfo.Display(status.Title))}");
        stdout.WriteLine($"  folder:   {status.Folder}");
        stdout.WriteLine($"  agent:    {status.Agent} · {status.Model}{(status.Effort is { } effort ? $" ({effort})" : string.Empty)}");
        stdout.WriteLine($"  live:     {(status.Live ? $"yes (pid {status.Pid})" : "no")}");
        stdout.WriteLine($"  context:  {status.ContextTokens:N0} tokens{(status.ContextWindow is { } window ? $" of {window:N0} ({Percent(status)})" : string.Empty)}");
        stdout.WriteLine($"  messages: {status.Messages}{(status.Queued > 0 ? $", {status.Queued} queued" : string.Empty)}");
        stdout.WriteLine($"  last use: {Timestamps.Local(status.LastUsedAt)}");
    }

    private static string Id(Parsed parsed) => parsed.Positionals.Count > 0 ? parsed.Positionals[0] : throw new UsageException("a session id is needed.");

    private static async Task<int> ListLiveAsync(SessionControl control, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count > 0)
        {
            throw new UsageException("sessions --live takes no session id.");
        }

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
            string where = folder is null ? $"  {s.Folder}" : string.Empty;
            stdout.WriteLine(LiveRow(s, where));
        }
        return ExitCode.Ok;
    }

    private static string Percent(SessionStatus s) => s.ContextPercent is { } p ? $"{p.ToString("0.0", CultureInfo.InvariantCulture)}% ctx" : "- ctx";

    private static async Task<int> StatusAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        var status = await control.StatusAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, status.ToJson());
        }
        else
        {
            PrintStatus(stdout, status);
        }

        return ExitCode.Ok;
    }

    private static int Stats(SessionControl control, string id, Parsed parsed, TextWriter stdout)
    {
        var stats = control.Stats(id);
        if (parsed.Json)
        {
            WriteJson(stdout, stats.ToJson());
        }
        else
        {
            stdout.Write(TerminalText.Clean(stats.ToText()));
        }

        return ExitCode.Ok;
    }

    private static int Read(SessionControl control, string id, Parsed parsed, TextWriter stdout)
    {
        if (parsed.Json)
        {
            stdout.WriteLine(control.ReadJson(id, parsed.Last, parsed.Subagents).ToJsonString(JsonOptions));
        }
        else
        {
            stdout.Write(TerminalText.Clean(TranscriptText.Render(control.Read(id, parsed.Last, parsed.Subagents))));
        }

        return ExitCode.Ok;
    }

    private static async Task<string> TextToSendAsync(Parsed parsed, CancellationToken cancellationToken)
    {
        string text;
        if (parsed.Positionals.Count > 1)
        {
            text = string.Join(' ', parsed.Positionals.Skip(1));
        }
        else if (Console.IsInputRedirected)
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            text = (await stdin.ReadToEndAsync(cancellationToken)).TrimEnd('\r', '\n');
        }
        else
        {
            throw new UsageException("give the text, or pipe it on stdin.");
        }

        return string.IsNullOrWhiteSpace(text) ? throw new UsageException("the message is empty.") : text;
    }

    private static async Task<int> SendAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Timeout is not null && !parsed.Wait)
        {
            throw new UsageException("--timeout needs --wait.");
        }

        if (parsed.Quiet && !parsed.Wait)
        {
            throw new UsageException("--quiet needs --wait.");
        }

        string text = await TextToSendAsync(parsed, cancellationToken);
        if (parsed.Wait)
        {
            return Report(stdout, parsed, await control.SendAndWaitAsync(id, text, parsed.Timeout, cancellationToken), id);
        }

        string result = await control.SendAsync(id, text, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["result"] = result });
        }
        else
        {
            stdout.WriteLine(result == ControlTarget.Queued ? $"Queued for session {id}: it joins the running turn at the next step." : $"Started a turn in session {id}.");
        }

        return ExitCode.Ok;
    }

    private static async Task<int> WaitAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count > 1)
        {
            throw new UsageException("wait takes only a session id.");
        }

        return Report(stdout, parsed, await control.WaitAsync(id, parsed.Timeout, cancellationToken), id);
    }

    /// <summary>Prints how a wait ended and returns its exit code: the headless ones when the turn ended, 4 for pending input, 5 for the timeout.</summary>
    private static int Report(TextWriter stdout, Parsed parsed, WaitOutcome outcome, string id)
    {
        if (parsed.Quiet)
        {
            return outcome.ExitCode;
        }

        if (parsed.Json)
        {
            var json = outcome.ToJson();
            json["id"] = id;
            WriteJson(stdout, json);
            return outcome.ExitCode;
        }
        switch (outcome.Outcome)
        {
            case "pending":
                stdout.WriteLine($"Session {id} is waiting for input:");
                PrintPending(stdout, outcome.Pending);
                stdout.WriteLine($"Answer with kc answer {id} <pending id> …, then kc wait {id}.");
                break;
            case "timeout":
                stdout.WriteLine($"Session {id} is still working; the timeout ran out.");
                break;
            default:
                if (outcome.Done?["finish"]?.GetValue<string>() is { } finish && finish != "stop")
                {
                    Console.Error.WriteLine($"kc: the turn ended: {finish}.");
                }

                stdout.WriteLine(TerminalText.Clean(outcome.Answer ?? string.Empty));
                break;
        }
        return outcome.ExitCode;
    }

    private static void PrintPending(TextWriter output, IReadOnlyList<PendingInfo> pending)
    {
        // What a session asks is its model's or an MCP server's text.
        var stdout = new CleanWriter(output);
        foreach (var p in pending)
        {
            var d = p.Details;
            switch (p.Kind)
            {
                case PendingInfo.Permission:
                    bool repeated = d["repeatedCalls"] is not null;
                    stdout.WriteLine(repeated ? $"{p.Id}  permission  the model has made the same {d["tool"]} call {d["repeatedCalls"]} times and was told to stop" : $"{p.Id}  permission  the agent wants to run {d["reason"]}");
                    foreach (var line in ((string?)d["text"] ?? string.Empty).Split('\n'))
                    {
                        stdout.WriteLine($"    {line}");
                    }

                    if (d["remembers"] is { } remembers)
                    {
                        stdout.WriteLine($"    \"always\" remembers {remembers} for this session");
                    }

                    stdout.WriteLine(repeated ? "    answer: allow | deny" : "    answer: allow | always | deny");
                    break;
                case PendingInfo.Elicitation:
                    stdout.WriteLine($"{p.Id}  elicitation  {d["server"]} asks: {d["message"]}");
                    if (d["schema"]?["properties"] is JsonObject properties)
                    {
                        foreach (var (name, property) in properties)
                            stdout.WriteLine($"    {name} ({property?["type"]}{(d["schema"]?["required"] is JsonArray required && required.Any(r => (string?)r == name) ? ", required" : string.Empty)}){(property?["description"] is { } text ? $": {text}" : string.Empty)}");
                    }

                    stdout.WriteLine("    answer: decline | cancel | a JSON object of the values");
                    break;
                default:
                    stdout.WriteLine($"{p.Id}  question");
                    int number = 0;
                    foreach (var q in d["questions"]!.AsArray())
                    {
                        stdout.WriteLine($"    {++number}. [{q!["header"]}] {q["question"]}{(q["multiSelect"]?.GetValue<bool>() == true ? " (several allowed: a|b)" : string.Empty)}");
                        foreach (var option in q["options"]!.AsArray())
                        {
                            stdout.WriteLine($"       - {option!["label"]}: {option["description"]}");
                        }
                    }
                    stdout.WriteLine("    answer: one value per question (an option label, or other:<text>), or decline");
                    break;
            }
        }
    }

    private static async Task<int> PendingAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        var pending = await control.PendingAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["pending"] = new JsonArray([.. pending.Select(p => (JsonNode)p.ToJson())]) });
        }
        else if (pending.Count == 0)
        {
            stdout.WriteLine($"Session {id} is not waiting for anything.");
        }
        else
        {
            PrintPending(stdout, pending);
        }

        return ExitCode.Ok;
    }

    private static async Task<int> AnswerAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count < 2)
        {
            throw new UsageException("a pending id is needed (see kc pending).");
        }

        string pendingId = parsed.Positionals[1];
        var values = parsed.Positionals.Skip(2).ToList();
        if (parsed.JsonValue is not null)
        {
            values.Add(parsed.JsonValue);
        }

        var pending = (await control.PendingAsync(id, cancellationToken)).FirstOrDefault(p => p.Id == pendingId);
        JsonObject answer;
        if (pending is null)
        {
            answer = new JsonObject();   // the session says whether it is unknown or already answered
        }
        else
        {
            string? stdin = null;
            if (pending.Kind == PendingInfo.Elicitation && values.Count == 0 && Console.IsInputRedirected)
            {
                using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                stdin = await reader.ReadToEndAsync(cancellationToken);
            }
            if (values.Count == 0 && stdin is null)
            {
                throw new UsageException("give the answer.");
            }

            answer = PendingAnswers.For(pending, values, stdin);
        }
        await control.AnswerAsync(id, pendingId, answer, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["pendingId"] = pendingId, ["answered"] = true });
        }
        else
        {
            stdout.WriteLine($"Answered {pendingId}.");
        }

        return ExitCode.Ok;
    }

    private static async Task<int> SwitchAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count != 2)
        {
            throw new UsageException($"{parsed.Command} takes a session id and one value.");
        }

        var status = await control.SwitchAsync(id, parsed.Command, parsed.Positionals[1], cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, status.ToJson());
        }
        else
        {
            stdout.WriteLine($"Session {id}: {status.Agent} · {status.Model}{(status.Effort is { } effort ? $" ({effort})" : string.Empty)}.");
        }

        return ExitCode.Ok;
    }

    private static async Task<int> CommandAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count < 2)
        {
            throw new UsageException("a command is needed (kc command --help lists them).");
        }

        // The argument is everything after the command name, so a title or a skill's text needs no quoting.
        string argument = string.Join(' ', parsed.Positionals.Skip(2));
        var (status, result) = await control.CommandAsync(id, parsed.Positionals[1], argument, cancellationToken);
        if (parsed.Json)
        {
            var json = new JsonObject { ["id"] = id, ["status"] = status.ToJson(), ["result"] = result.Text };
            if (result.Undone is { } undone)
            {
                json["undone"] = new JsonObject { ["prompt"] = undone.Prompt, ["changedFiles"] = new JsonArray([.. undone.ChangedFiles.Select(f => (JsonNode)JsonValue.Create(f)!)]) };
            }

            WriteJson(stdout, json);
        }
        else
        {
            stdout.WriteLine(TerminalText.Clean(result.Text));
        }

        return ExitCode.Ok;
    }

    private static async Task<int> CancelAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        string result = await control.CancelAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["result"] = result });
        }
        else
        {
            stdout.WriteLine(result == ControlTarget.Cancelled ? $"Cancelled the running turn of session {id}." : $"Session {id} has no turn running.");
        }

        return ExitCode.Ok;
    }

    private static async Task<int> EndAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        await control.EndAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["result"] = "ending" });
        }
        else
        {
            stdout.WriteLine($"Ending session {id}.");
        }

        return ExitCode.Ok;
    }

    private static async Task<int> EventsAsync(SessionControl control, string id, TextWriter stdout, CancellationToken cancellationToken)
    {
        await foreach (var line in control.EventsAsync(id, cancellationToken))
        {
            await stdout.WriteLineAsync(line);
        }

        return ExitCode.Ok;
    }

    internal sealed record Parsed(string Command, List<string> Positionals, bool Json, bool All, int? Last, bool Wait, TimeSpan? Timeout, string? JsonValue, bool Quiet, bool Subagents);

    /// <summary>Writes lines through <see cref="TerminalText.Clean"/>.</summary>
    private sealed class CleanWriter(TextWriter inner)
    {
        public void WriteLine(string text) => inner.WriteLine(TerminalText.Clean(text));
    }
}
