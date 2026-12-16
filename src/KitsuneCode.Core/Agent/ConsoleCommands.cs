using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The console commands of one session (<c>/title</c>, <c>/undo</c>, <c>/compact</c> and the like), the logic once: the window's
/// slash commands and the control pipe both call it, and a front end only carries a command out (confirms, shows, redraws).
/// A command never asks; the rules for a turn in progress are enforced here. Every command carried out is reported to the session's followers
/// as a <see cref="CommandRan"/> event, so a front end that runs one gets it on the stream without doing anything.
/// </summary>
/// <param name="session">The session the commands act on.</param>
/// <param name="running">Whether a turn is running.</param>
/// <param name="send">Delivers a user message (steering a running turn, else starting one); returns <see cref="ControlTarget.Queued"/> or <see cref="ControlTarget.Started"/>.</param>
/// <param name="startRun">Starts the run of <see cref="CompactNow"/>, <see cref="ContinueRun"/>, <see cref="ReviewNow"/> or <see cref="GoalNow"/> on the front end's turn owner; null for a front end that can't.</param>
public sealed class ConsoleCommands(
    AgentSession session,
    Func<bool> running,
    Func<string, CancellationToken, Task<string>> send,
    Action<SessionCommand>? startRun)
{
    public const string LoopUsage = "Usage: loop <interval> <prompt>, the interval in minutes or as 30s, 5m, 1h (1 minute to 24 hours); loop alone clears the schedule.";

    public const string RunInProgress = "A run is in progress; wait for it (kc wait) or stop it (kc cancel), then try again.";

    private static readonly HashSet<string> BuiltInNames =
    [
        "title",
        "undo",
        "continue",
        "clear",
        "compact",
        "cd",
        "agent",
        "model",
        "effort",
        "mcp",
        "review",
        "goal",
        "loop",
    ];

    private static readonly HashSet<string> RunStartingNames = ["compact", "continue", "review", "goal"];

    /// <summary>The model in use and whether it sees images, with where that answer came from (config, server, Anthropic or default).</summary>
    public static string ModelSummary(AgentSession session)
    {
        string source = session.LoadedModelLookup.IsCompleted ? session.VisionSource : "still asking the server";
        return $"Model: {session.Model.Name}. Sees images: {(session.Vision ? "yes" : "no")} ({source}).";
    }

    /// <summary>The name a command is looked up by: without a leading slash, in lower case.</summary>
    public static string Canonical(string name) => name.Trim().TrimStart('/').ToLowerInvariant();

    /// <summary>Whether <paramref name="name"/> is one of the built-in commands rather than a skill.</summary>
    public static bool IsBuiltIn(string name) => BuiltInNames.Contains(Canonical(name));

    /// <summary>Whether a built-in command starts a run (<c>compact</c>, <c>continue</c>, <c>review</c>, <c>goal</c> with text); a skill does too, which only the session knows.</summary>
    public static bool StartsRun(string name) => RunStartingNames.Contains(Canonical(name));

    /// <summary>A loop's interval: a bare number of minutes, or a duration such as <c>30s</c>, <c>5m</c>, <c>1h</c>. The range is checked where the loop is set.</summary>
    public static bool TryParseInterval(string text, out TimeSpan interval)
    {
        if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int minutes))
        {
            interval = TimeSpan.FromMinutes(minutes);
            return true;
        }

        return Duration.TryParse(text, out interval);
    }

    /// <summary>
    /// Runs a command by name: a built-in one, else the agent's skill of that name. A refusal (an unknown name, a missing argument, a turn in
    /// progress) is a <see cref="SessionException"/>.
    /// </summary>
    public async Task<CommandResult> RunAsync(string name, string argument, CancellationToken cancellationToken)
    {
        argument = argument.Trim();
        switch (Canonical(name))
        {
            case "title":
                return Title(argument);
            case "undo":
                return Undo();
            case "continue":
                return Continue();
            case "clear":
                return Clear();
            case "compact":
                return Compact();
            case "review":
                return Review(Required("review", argument, "the text to check"));
            case "goal":
                return Goal(argument);
            case "loop":
                return Loop(argument);
            case "cd":
                return ChangeFolder(argument);
            case "agent":
                return SwitchAgent(Required("agent", argument, "a name"));
            case "model":
                return SwitchModel(Required("model", argument, "a model"));
            case "effort":
                return SetEffort(Required("effort", argument, "a level"));
            case "mcp":
                string[] words = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return await Mcp(words.FirstOrDefault() ?? string.Empty, words.Length > 1 ? words[1] : string.Empty, cancellationToken);
            default:
                return await Skill(name, argument, cancellationToken);
        }
    }

    public CommandResult Title(string title)
    {
        title = Required("title", title, "the new title");
        session.Rename(title);
        return Report("title", title, new CommandResult($"Renamed the session to \"{title}\"."));
    }

    public CommandResult Undo()
    {
        RefuseWhileRunning();
        if (session.UndoLastTurn() is not { } undone)
        {
            return Report("undo", string.Empty, new CommandResult("Nothing to undo."));
        }

        return Report("undo", string.Empty, new CommandResult($"Undid the last turn. File changes are not reverted.{undone.ChangedFilesNote}", undone));
    }

    public CommandResult Clear()
    {
        RefuseWhileRunning();
        bool hadGoal = session.Goal is not null;
        var unscheduled = session.Clear();
        string text = "Cleared the session.";
        if (hadGoal)
        {
            text += " The goal is removed.";
        }

        if (unscheduled.Count > 0)
        {
            text += $" Removed from the schedule: {Listed(unscheduled)}.";
        }

        // Reported before the hooks, which may add messages: the cut is never hidden behind what follows it.
        var cleared = Report("clear", string.Empty, new CommandResult(text));

        // The hooks start before anyone can start a run, so that run finds them pending and waits for them.
        _ = session.StartAsync("clear", CancellationToken.None).ContinueWith(
            hooks => session.Notify($"SessionStart hooks failed: {hooks.Exception!.GetBaseException().Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return cleared;
    }

    /// <summary>Moves the session to <paramref name="folder"/>; without one, tells the current folder (which works during a turn).</summary>
    public CommandResult ChangeFolder(string folder)
    {
        if (folder.Length == 0)
        {
            return Report("cd", folder, new CommandResult($"Working folder: {session.WorkingFolder}"));
        }

        RefuseWhileRunning();
        string old = session.WorkingFolder;
        session.ChangeFolder(folder);
        return Report("cd", folder, session.WorkingFolder == old
            ? new CommandResult($"Already in {old}.")
            : new CommandResult($"Working folder: {session.WorkingFolder} (was {old}). The session moved with it; the model is told."));
    }

    public CommandResult SwitchAgent(string name)
    {
        RefuseWhileRunning();
        session.SwitchAgent(name);
        return Report("agent", name, new CommandResult($"Agent: {session.Agent.Name}. From the next call on, its system prompt and tools apply."));
    }

    public CommandResult SwitchModel(string name)
    {
        RefuseWhileRunning();
        session.SwitchModel(name);
        return Report("model", name, new CommandResult(ModelSummary(session)));
    }

    public CommandResult SetEffort(string level)
    {
        RefuseWhileRunning();
        session.SetReasoningEffort(level);
        return Report("effort", level, new CommandResult($"Reasoning effort: {level}."));
    }

    public CommandResult Compact()
    {
        RefuseWhileRunning();
        StartRun(new CompactNow());
        return Report("compact", string.Empty, new CommandResult("Compacting the session. kc wait gives the outcome.", Delivery: ControlTarget.Started));
    }

    /// <summary>Starts a review of the session's work against <paramref name="text"/>; the answer is added to the session when the run ends.</summary>
    public CommandResult Review(string text)
    {
        text = Required("review", text.Trim(), "the text to check");
        RefuseWhileRunning();
        RequireFolder();
        StartRun(new ReviewNow(text));
        var result = new CommandResult(
            "Reviewing the session's work. kc wait gives the outcome; the answer is added to the session.",
            Delivery: ControlTarget.Started);
        return Report("review", text, result);
    }

    /// <summary>
    /// With text: sets it as the session's goal (replacing one) and starts working towards it, as a run that lasts until the goal loop ends; refused while a run is going.
    /// Without text: removes the goal, which also ends a loop that is running, after its current turn.
    /// </summary>
    public CommandResult Goal(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return RemoveGoal();
        }

        if (!session.CanHaveGoal)
        {
            throw new SessionException("A child session has no goal.");
        }

        if (HasLoop())
        {
            throw new SessionException("The session has a loop, and a goal and a loop don't combine: clear the loop first (loop alone).");
        }

        RefuseWhileRunning();
        RequireFolder();
        StartRun(new GoalNow(text));
        var result = new CommandResult(
            "Working towards the goal. kc wait ends when the goal is reached, the loop pauses or it is stopped.",
            Delivery: ControlTarget.Started);
        return Report("goal", text, result);
    }

    /// <summary>
    /// With an interval and a prompt: sets the session's loop, which sends the prompt that long from now and again that long after each turn it
    /// starts, replacing the loop there was. Alone: clears the whole schedule, the loop and the model's wake-up, and lists what it removed. Both work
    /// during a turn; a loop that comes due during one runs when it ends.
    /// </summary>
    public CommandResult Loop(string argument)
    {
        argument = argument.Trim();
        if (argument.Length == 0)
        {
            var removed = session.ClearSchedule();
            string cleared = removed.Count == 0 ? "Nothing is scheduled." : $"Removed from the schedule: {Listed(removed)}.";
            return Report("loop", argument, new CommandResult(cleared));
        }

        string[] words = argument.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length < 2 || !TryParseInterval(words[0], out var interval))
        {
            throw new SessionException(LoopUsage);
        }

        if (session.Goal is not null)
        {
            throw new SessionException("The session has a goal, and a loop and a goal don't combine: remove the goal first (goal alone).");
        }

        var replaced = session.SetLoop(interval, words[1]);
        string every = Duration.Format(interval);
        string text = $"Loop: \"{words[1]}\" in {every}, then {every} after each turn it starts.";
        if (replaced is not null)
        {
            text += $" It replaces the {replaced.Summary}.";
        }

        return Report("loop", argument, new CommandResult(text));
    }

    public CommandResult Continue()
    {
        RefuseWhileRunning();
        RequireFolder();
        SessionController.EnsureCanContinue(session);
        StartRun(new ContinueRun());
        return Report("continue", string.Empty, new CommandResult("Continuing the turn that stopped. kc wait gives the outcome.", Delivery: ControlTarget.Started));
    }

    /// <summary>
    /// <c>connect</c> and <c>reconnect</c> (the same thing: the server's client is made again) and <c>disconnect</c>, for this session only. Replies once the
    /// server has answered; a server that did not connect is a result, not a refusal.
    /// Only <paramref name="maySignIn"/> (<c>c</c> in <c>/mcp</c>) starts a sign-in; from anywhere else a server that needs one is told so.
    /// </summary>
    public async Task<CommandResult> Mcp(string action, string server, CancellationToken cancellationToken, bool maySignIn = false)
    {
        const string Usage = "Usage: mcp connect|disconnect|reconnect <server>";
        if (server.Length == 0 || action is not ("connect" or "reconnect" or "disconnect"))
        {
            throw new SessionException(Usage);
        }

        RefuseWhileRunning();
        if (action == "disconnect")
        {
            await session.Mcp.DisconnectAsync(server, cancellationToken);
            return Report("mcp", $"{action} {server}", new CommandResult($"{server} is disconnected for this session: its tools stay offered, and a call to one says it is offline."));
        }

        var status = await session.Mcp.ReconnectAsync(server, session.Agent.Config, cancellationToken, maySignIn);
        if (status.State == McpServerState.NeedsSignIn)
        {
            return Report("mcp", $"{action} {server}", new CommandResult($"'{status.Name}' needs a sign-in, which can only be done in the window: c on '{status.Name}' in /mcp"));
        }

        return Report("mcp", $"{action} {server}", new CommandResult($"{status.Name}: {status.State}{(status.Error is null ? $", {status.ToolCount} tools" : $" ({status.Error})")}"));
    }

    /// <summary>A skill is a message: its instructions, then <paramref name="argument"/>, steering a running turn as a sent message does.</summary>
    public async Task<CommandResult> Skill(string name, string argument, CancellationToken cancellationToken)
    {
        if (session.Agent.Skills.Find(name.Trim().TrimStart('/')) is not { } skill)
        {
            throw new SessionException($"Unknown command {name.Trim().TrimStart('/')}.");
        }

        RequireFolder();
        string sent = await send(argument.Length == 0 ? skill.Body : skill.Body + "\n\n" + argument, cancellationToken);
        string text = sent == ControlTarget.Queued
            ? $"Queued skill {skill.Name}: it joins the running turn at the next step."
            : $"Started a turn with skill {skill.Name}. kc wait gives the outcome.";
        return Report(skill.Name, argument, new CommandResult(text, Delivery: sent));
    }

    private static string Listed(IEnumerable<ScheduleEntry> entries) => string.Join("; ", entries.Select(e => e.Summary));

    private static string Required(string command, string value, string what) =>
        value.Length > 0 ? value : throw new SessionException($"{command} needs {what}.");

    private bool HasLoop() => session.Schedule.Any(e => !e.IsWakeUp);

    private void RefuseWhileRunning()
    {
        if (running())
        {
            throw new SessionException(RunInProgress);
        }
    }

    private void RequireFolder()
    {
        if (session.FolderMissing)
        {
            throw new SessionException($"The session's folder {session.WorkingFolder} no longer exists.");
        }
    }

    private void StartRun(SessionCommand run)
    {
        if (startRun is null)
        {
            throw new SessionException("This session can't start a run from a command.");
        }

        startRun(run);
    }

    private CommandResult Report(string name, string argument, CommandResult result)
    {
        session.Emit(new CommandRan(name, argument, result.Text, session.LastSeq));
        return result;
    }

    private CommandResult RemoveGoal()
    {
        if (session.Goal is null)
        {
            return Report("goal", string.Empty, new CommandResult("no goal set"));
        }

        session.SetGoal(null);
        return Report("goal", string.Empty, new CommandResult("goal removed"));
    }
}
