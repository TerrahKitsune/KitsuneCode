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
using KitsuneCode.Core.Events;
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
          kc read <id> [--last N | --from <message id> [--last N] | --context] [--subagents] [--json]
          kc stats <id> [--json]
          kc send <id> [text] [--image <file>]... [--wait [--timeout 10m] [--quiet] | --events [--timeout 10m]] [--json]     (the text comes from stdin when it is not given; after -- it is all text)
          kc wait <id> [--timeout 10m] [--quiet | --json]
          kc pending <id> [--json]
          kc answer <id> <pending id> allow | always | deny
          kc answer <id> <pending id> decline | cancel | '{"field":"value"}'     (elicitation; JSON may come from stdin)
          kc answer <id> <pending id> <value per question> | decline            (question: option label, other:<text>, a|b for several)
          kc answer <id> <pending id> <answer> --events [--timeout 10m]          (answer, then the turn's events until it ends or asks again)
          kc agent <id> <name> | kc model <id> <provider/key> | kc effort <id> <level>   (between turns)
          kc command <id> <command> [argument] [--json]                           (a console command of the session: title, undo, compact, ...)
          kc command <id> compact|continue|<skill> [argument] --wait [--timeout 10m] [--quiet] | --events [--timeout 10m]
          kc mcp <id> [--json]                                                   (the session's MCP servers and how each is doing)
          kc queue <id> [--json]                                                 (the messages waiting for the running turn)
          kc unqueue <id> <queued id> [--json]                                   (take a queued message back)
          kc cancel <id> [--json]
          kc end <id> [--json]                                                   (a kc run --cli-interactive session)
          kc events <id> [--from <message id> [--last N]] [--until-done [--timeout 10m]]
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
                "mcp" => await McpAsync(control, Id(parsed), parsed, stdout, token),
                "queue" => await QueueAsync(control, Id(parsed), parsed, stdout, token),
                "unqueue" => await UnqueueAsync(control, Id(parsed), parsed, stdout, token),
                "cancel" => await CancelAsync(control, Id(parsed), parsed, stdout, token),
                "end" => await EndAsync(control, Id(parsed), parsed, stdout, token),
                "events" => await EventsAsync(control, Id(parsed), parsed, stdout, token),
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
        bool json = false, all = false, wait = false, quiet = false, subagents = false, events = false, untilDone = false, context = false;
        string? from = null;
        var images = new List<string>();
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
                case "--events":
                    events = true;
                    break;
                case "--until-done":
                    untilDone = true;
                    break;
                case "--image":
                    images.Add(i + 1 < args.Length && args[i + 1].Length > 0 ? Path.GetFullPath(args[++i]) : throw new UsageException("--image takes an image file."));
                    break;
                case "--context":
                    context = true;
                    break;
                case "--from":
                    from = i + 1 < args.Length && args[i + 1].Length > 0 ? args[++i] : throw new UsageException("--from takes a message id.");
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

        return new Parsed(args[0], positionals, json, all, last, wait, timeout, jsonValue, quiet, subagents, events, untilDone, from, context, images);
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
        if (parsed.Context && (parsed.From is not null || parsed.Last is not null || parsed.Subagents))
        {
            throw new UsageException("--context takes no --from, --last or --subagents.");
        }

        if (parsed.From is not null && parsed.Subagents)
        {
            throw new UsageException("--from takes no --subagents.");
        }

        RequireNoFollowOptions(parsed);

        // One event per line whatever the options: --json is accepted for the scripts that pass it.
        IReadOnlyList<SessionEvent> replay;
        if (parsed.Context)
        {
            replay = control.ReplayContext(id);
        }
        else if (parsed.From is { } from)
        {
            replay = control.ReplaySince(id, from, parsed.Last);
        }
        else
        {
            replay = control.Replay(id, parsed.Last, parsed.Subagents);
        }

        foreach (var e in replay)
        {
            stdout.WriteLine(RunEventJson.ToJson(e).ToJsonString(JsonOptions));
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
        RequireWaitOptions(parsed);
        string text = await TextToSendAsync(parsed, cancellationToken);
        if (parsed.Events)
        {
            return await FollowedAsync(stdout, onLine => control.SendAndFollowAsync(id, text, parsed.Timeout, onLine, cancellationToken, parsed.Images));
        }

        if (parsed.Wait)
        {
            return Report(stdout, parsed, await control.SendAndWaitAsync(id, text, parsed.Timeout, cancellationToken, parsed.Images), id);
        }

        string result = await control.SendAsync(id, text, cancellationToken, parsed.Images);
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

        if (parsed.Wait || parsed.Quiet || parsed.UntilDone || parsed.From is not null || parsed.Context || parsed.Images.Count > 0)
        {
            throw new UsageException("answer takes only --events and --timeout.");
        }

        if (parsed.Timeout is not null && !parsed.Events)
        {
            throw new UsageException("--timeout needs --events.");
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

        if (parsed.Events)
        {
            return await FollowedAsync(stdout, onLine => control.AnswerAndFollowAsync(id, pendingId, answer, parsed.Timeout, onLine, cancellationToken));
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

        RequireWaitOptions(parsed);

        // The argument is everything after the command name, so a title or a skill's text needs no quoting.
        string name = parsed.Positionals[1];
        string argument = string.Join(' ', parsed.Positionals.Skip(2));
        if ((parsed.Wait || parsed.Events) && ConsoleCommands.IsBuiltIn(name) && !ConsoleCommands.StartsRun(name))
        {
            throw new UsageException($"--wait and --events apply to the commands that start a run (compact, continue, a skill), not to {name}.");
        }

        if (parsed.Events)
        {
            return await FollowedAsync(stdout, onLine => control.CommandAndFollowAsync(id, name, argument, parsed.Timeout, onLine, cancellationToken));
        }

        if (parsed.Wait)
        {
            return Report(stdout, parsed, await control.CommandAndWaitAsync(id, name, argument, parsed.Timeout, cancellationToken), id);
        }

        var (status, result) = await control.CommandAsync(id, name, argument, cancellationToken);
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

    private static async Task<int> McpAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        RequireOnlyId(parsed);
        var servers = await control.McpServersAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["servers"] = new JsonArray([.. servers.Select(s => (JsonNode)McpServerJson.ToJson(s))]) });
            return ExitCode.Ok;
        }

        if (servers.Count == 0)
        {
            stdout.WriteLine($"Session {id} has no MCP servers.");
            return ExitCode.Ok;
        }

        foreach (var s in servers)
        {
            string error = s.Error is null ? string.Empty : $"  {s.Error}";
            stdout.WriteLine(TerminalText.Clean($"{s.Name}  {McpServerJson.ToJson(s)["transport"]}  {McpServerJson.State(s.State)}  {s.ToolCount} tools{error}"));
        }

        return ExitCode.Ok;
    }

    private static async Task<int> QueueAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        RequireOnlyId(parsed);
        var queued = await control.QueuedAsync(id, cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["queued"] = new JsonArray([.. queued.Select(q => (JsonNode)q.ToJson())]) });
            return ExitCode.Ok;
        }

        if (queued.Count == 0)
        {
            stdout.WriteLine($"Session {id} has no queued messages.");
            return ExitCode.Ok;
        }

        foreach (var q in queued)
        {
            string images = q.Images.Count == 0 ? string.Empty : $"  [{q.Images.Count} image{(q.Images.Count == 1 ? string.Empty : "s")}]";
            stdout.WriteLine(TerminalText.Clean($"{q.Id}  {q.Text.ReplaceLineEndings(" ")}{images}"));
        }

        return ExitCode.Ok;
    }

    private static async Task<int> UnqueueAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Positionals.Count != 2)
        {
            throw new UsageException("unqueue takes a session id and the id of a queued message (see kc queue).");
        }

        var removed = await control.UnqueueAsync(id, parsed.Positionals[1], cancellationToken);
        if (parsed.Json)
        {
            WriteJson(stdout, new JsonObject { ["id"] = id, ["removed"] = removed.ToJson() });
        }
        else
        {
            stdout.WriteLine(TerminalText.Clean($"Took back {removed.Id}: {removed.Text.ReplaceLineEndings(" ")}"));
        }

        return ExitCode.Ok;
    }

    private static void RequireOnlyId(Parsed parsed)
    {
        if (parsed.Positionals.Count != 1)
        {
            throw new UsageException($"{parsed.Command} takes only a session id.");
        }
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

    private static async Task<int> EventsAsync(SessionControl control, string id, Parsed parsed, TextWriter stdout, CancellationToken cancellationToken)
    {
        if (parsed.Timeout is not null && !parsed.UntilDone)
        {
            throw new UsageException("--timeout needs --until-done.");
        }

        if (parsed.Last is not null && parsed.From is null)
        {
            throw new UsageException("--last needs --from.");
        }

        if (parsed.Wait || parsed.Events || parsed.Quiet || parsed.Context || parsed.Subagents)
        {
            throw new UsageException("events takes only --from, --last, --until-done and --timeout.");
        }

        var options = new FollowOptions(parsed.From, parsed.Last, parsed.UntilDone, parsed.Timeout);
        return await FollowedAsync(stdout, onLine => control.FollowAsync(id, options, onLine, cancellationToken), parsed.UntilDone);
    }

    /// <summary>Prints the events of a follow as they come and returns the exit code of the wait it ended with: that of a turn that ended, 4 for pending input, 5 for the timeout.</summary>
    private static async Task<int> FollowedAsync(TextWriter stdout, Func<Func<string, Task>, Task<WaitOutcome?>> follow, bool endsWithOutcome = true)
    {
        var outcome = await follow(line => stdout.WriteLineAsync(line));
        if (outcome is null && endsWithOutcome)
        {
            throw new SessionException("The session closed the stream before the turn ended.");
        }

        return outcome?.ExitCode ?? ExitCode.Ok;
    }

    private static void RequireWaitOptions(Parsed parsed)
    {
        if (parsed.Images.Count > 0 && parsed.Command != "send")
        {
            throw new UsageException("--image belongs to kc send.");
        }

        if (parsed.Events && (parsed.Wait || parsed.Quiet))
        {
            throw new UsageException("--events excludes --wait and --quiet.");
        }

        if (parsed.Timeout is not null && !parsed.Wait && !parsed.Events)
        {
            throw new UsageException("--timeout needs --wait or --events.");
        }

        if (parsed.Quiet && !parsed.Wait)
        {
            throw new UsageException("--quiet needs --wait.");
        }

        if (parsed.UntilDone || parsed.From is not null || parsed.Context)
        {
            throw new UsageException($"{parsed.Command} takes no --until-done, --from or --context.");
        }
    }

    private static void RequireNoFollowOptions(Parsed parsed)
    {
        if (parsed.Wait || parsed.Events || parsed.Quiet || parsed.UntilDone || parsed.Timeout is not null)
        {
            throw new UsageException("read takes only --last, --from, --context and --subagents.");
        }
    }

    internal sealed record Parsed(string Command, List<string> Positionals, bool Json, bool All, int? Last, bool Wait, TimeSpan? Timeout, string? JsonValue, bool Quiet, bool Subagents, bool Events, bool UntilDone, string? From, bool Context, IReadOnlyList<string> Images);

    /// <summary>Writes lines through <see cref="TerminalText.Clean"/>.</summary>
    private sealed class CleanWriter(TextWriter inner)
    {
        public void WriteLine(string text) => inner.WriteLine(TerminalText.Clean(text));
    }
}
