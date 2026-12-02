using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Hooks;

/// <summary>
/// Runs an agent's hooks: external commands with one JSON object on stdin and JSON on stdout (Claude Code's
/// command-hook schema). Exit 0 with empty output adds nothing; exit 2 blocks with stderr as the reason; any other
/// exit, a timeout or unreadable output is logged and the run carries on. Hooks run one after another; their
/// <c>additionalContext</c> is joined, and the first block wins.
/// </summary>
public sealed class HookRunner(AgentConfig agent, FileLog log, Func<string>? workingFolder = null)
{
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly TimeSpan DrainAfterExit = TimeSpan.FromMilliseconds(500);

    /// <summary>Splits a command line into the program and the rest, which is passed on as typed.</summary>
    public static (string File, string Arguments) SplitCommand(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int close = command.IndexOf('"', 1);
            return close < 0 ? (command.Trim('"'), string.Empty) : (command[1..close], command[(close + 1)..].Trim());
        }
        int space = command.IndexOfAny([' ', '\t']);
        return space < 0 ? (command, string.Empty) : (command[..space], command[(space + 1)..].Trim());
    }

    public bool Has(string hookEvent) => agent.Hooks.TryGetValue(hookEvent, out var hooks) && hooks.Count > 0;

    /// <summary>Runs the hooks of <paramref name="hookEvent"/> that match <paramref name="toolName"/> (when given).</summary>
    public async Task<HookOutcome> RunAsync(string hookEvent, JsonObject input, string? toolName, CancellationToken cancellationToken)
    {
        if (!agent.Hooks.TryGetValue(hookEvent, out var hooks))
        {
            return HookOutcome.None;
        }

        var contexts = new List<string>();
        foreach (var hook in hooks)
        {
            if (hook.Match is { } match && (toolName is null || !PermissionRules.Wildcard(match).IsMatch(toolName)))
            {
                continue;
            }

            var outcome = await RunOneAsync(hookEvent, hook, input, cancellationToken);
            if (outcome.AdditionalContext is { Length: > 0 } context)
            {
                contexts.Add(context);
            }

            if (outcome.Block)
            {
                return outcome with { AdditionalContext = Join(contexts) };
            }
        }
        return new HookOutcome(Join(contexts), false, null);
    }

    private static async Task WriteInputAsync(Process process, string json, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(json.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<string> Completed(Task<string> read)
    {
        try
        {
            return await read;
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static string? Join(List<string> parts) => parts.Count == 0 ? null : string.Join("\n\n", parts);

    private static HookOutcome Parse(string hookEvent, JsonObject json)
    {
        var specific = json["hookSpecificOutput"] as JsonObject;
        string? context = Text(specific?["additionalContext"]);
        if (hookEvent == "PreToolUse" && Text(specific?["permissionDecision"]) == "deny")
        {
            return new HookOutcome(context, true, Text(specific?["permissionDecisionReason"]) ?? "Denied by a hook.");
        }

        if (Text(json["decision"]) == "block")
        {
            return new HookOutcome(context, true, Text(json["reason"]) ?? "Blocked by a hook.");
        }

        return new HookOutcome(context, false, null);
    }

    /// <summary>A field that is text; a hook that writes another kind of value there said nothing.</summary>
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Shorten(string text) => text.Length <= 500 ? text : text[..500] + "…";

    private async Task<HookOutcome> RunOneAsync(string hookEvent, HookConfig hook, JsonObject input, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();

        // A PreToolUse hook is a gate: one that can't say yes or no stops the call, instead of letting it through.
        HookOutcome Failed(string why) => hookEvent == "PreToolUse" ? new HookOutcome(null, true, $"Blocked: the PreToolUse hook '{hook.Command}' {why}.") : HookOutcome.None;
        var (file, arguments) = SplitCommand(KitsunePaths.Expand(hook.Command));
        var start = new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        ToolProcess.Prepare(start, agent.EnvRemove);
        if (workingFolder?.Invoke() is { } folder && Directory.Exists(folder))
        {
            start.WorkingDirectory = folder;
        }

        using var job = JobObject.Create(killOnClose: false);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Write($"hook {hookEvent} '{hook.Command}' could not start", e);
            return Failed("could not start");
        }
        job.TryAdd(process);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(hook.TimeoutMs);
        using var stopReading = new CancellationTokenSource();
        var stdout = process.StandardOutput.ReadToEndAsync(stopReading.Token);
        var stderr = process.StandardError.ReadToEndAsync(stopReading.Token);

        // Not awaited before the exit: a hook that never reads its input must not hold the run past its timeout.
        var writing = WriteInputAsync(process, input.ToJsonString(Compact), timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            job.Terminate();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            stopReading.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            log.Write($"hook {hookEvent} '{hook.Command}' timed out after {hook.TimeoutMs} ms and was stopped");
            return Failed($"timed out after {hook.TimeoutMs} ms");
        }

        // A background child can hold the pipes open: read what is there, then stop.
        await Task.WhenAny(Task.WhenAll(stdout, stderr, writing), Task.Delay(DrainAfterExit, CancellationToken.None));
        stopReading.Cancel();
        string output = (await Completed(stdout)).Trim();
        string error = (await Completed(stderr)).Trim();
        log.Write($"hook {hookEvent} '{hook.Command}' exit {process.ExitCode} in {watch.ElapsedMilliseconds} ms");

        if (process.ExitCode == 2)
        {
            return new HookOutcome(null, true, error.Length > 0 ? error : "Blocked by a hook.");
        }

        if (process.ExitCode != 0)
        {
            log.Write($"hook {hookEvent} '{hook.Command}' failed: {Shorten(error)}");
            return Failed($"exited with code {process.ExitCode}");
        }
        if (output.Length == 0)
        {
            return HookOutcome.None;
        }

        try
        {
            if (JsonNode.Parse(output) is not JsonObject json)
            {
                log.Write($"hook {hookEvent} '{hook.Command}' wrote JSON that isn't an object: {Shorten(output)}");
                return Failed("wrote JSON that isn't an object");
            }
            return Parse(hookEvent, json);
        }
        catch (JsonException)
        {
            log.Write($"hook {hookEvent} '{hook.Command}' wrote output that isn't JSON: {Shorten(output)}");
            return Failed("wrote output that isn't JSON");
        }
    }
}
