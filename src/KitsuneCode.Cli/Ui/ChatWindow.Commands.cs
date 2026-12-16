using KitsuneCode.Core;
using System.Globalization;
using System.Text;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Cli.Ui;

/// <content>Slash commands.</content>
internal sealed partial class ChatWindow
{
    public static readonly SlashCommand[] Commands =
    [
        new("/help", "list commands and keys"),
        new("/agent", "switch agent; without a name, the agents with their tools and permissions"),
        new("/model", "switch model (picker without an id; enabled models only)"),
        new("/providers", "providers and their models: add, remove, enable, disable"),
        new("/effort", "set reasoning effort"),
        new("/new", "new session in this folder"),
        new("/clear", "empty this session (asks first), keeping its id and title"),
        new("/undo", "take back the last prompt and its turn; the prompt returns to the input box"),
        new("/continue", "carry on a turn that stopped (a dropped connection, a crash) without sending a message"),
        new("/cd", "change the session's working folder: /cd <folder>; alone shows the current one"),
        new("/sessions", "this folder's sessions: open, delete, move"),
        new("/projects", "all folders with sessions, missing ones marked"),
        new("/resume", "switch to a session: /resume [id]; alone, the last used one in this folder"),
        new("/title", "rename the session: /title <text>"),
        new("/compact", "compact now"),
        new("/review", "have a reviewer check the work against a text: /review <text>"),
        new("/goal", "work until a reviewer says a text holds: /goal <text>; alone removes the goal"),
        new("/loop", "send a prompt every interval after its own turn: /loop <interval> <prompt> (minutes, or 30s, 5m, 1h); alone clears the schedule"),
        new("/export", "export this session: /export [file]"),
        new("/expand", "expand all blocks"),
        new("/collapse", "collapse all blocks"),
        new("/copy", "copy the last answer"),
        new("/mcp", "MCP servers: connect, disconnect, tools, add, remove; /mcp reconnect <name>"),
        new("/exit", "quit (Ctrl+C doesn't); /quit does the same"),
    ];

    private const string Keys = "Keys: Enter sends · Shift+Enter new line · Ctrl+V or terminal paste · drop an image file to attach it · Tab / Shift+Tab next / previous agent · Ctrl+T moves into the transcript (Esc or Ctrl+T back) · " +
        "in the transcript ↑↓ pick a block, Enter/Space toggles; a click on a tool or thinking row toggles it · drag selects and copies, Ctrl+C copies · PgUp/PgDn/wheel/Ctrl+Home/Ctrl+End scroll · Esc Esc cancels · " +
        "a leading space sends text that starts with /";

    /// <summary>The models the picker lists: those that can be used, sorted by provider and then key, so a provider's models stand together.</summary>
    internal static List<string> PickerOrder(AppConfig app) =>
        [.. app.AvailableModels.OrderBy(name => app.Find(name)!.Provider, StringComparer.Ordinal).ThenBy(name => app.Find(name)!.Key, StringComparer.Ordinal)];

    /// <summary>
    /// One row per model for the picker: its full name, its context window and output limit in tokens, whether it takes images, and the id
    /// on the provider when that differs from the key. What the config leaves to the server is known only for the model in use
    /// (<paramref name="detected"/>); for the others it shows as <c>?</c>.
    /// </summary>
    internal static string[] ModelRows(AppConfig app, IReadOnlyList<string> names, Func<string, (int? Context, bool? Vision)>? detected = null)
    {
        var rows = names.Select(name =>
        {
            var model = app.Find(name)!;
            bool single = app.Providers[model.Provider].Type == ProviderType.Single;
            var (context, vision) = detected?.Invoke(name) ?? (null, null);
            vision ??= model.Vision ?? (app.Providers[model.Provider].Type == ProviderType.Anthropic ? true : null);
            return (Name: name, Offline: model.IsOffline,
                Context: (model.ContextWindow ?? context)?.ToString("N0", CultureInfo.InvariantCulture) ?? "?",
                Output: model.NoOutputLimit ? "none" : model.MaxOutputTokens.ToString("N0", CultureInfo.InvariantCulture),
                Images: vision switch { true => "images", false => "no images", null => "images ?" },
                Id: !single && model.Id != model.Key ? model.Id : string.Empty);
        }).ToList();
        int name = rows.Max(r => r.Name.Length), context = rows.Max(r => r.Context.Length), output = rows.Max(r => r.Output.Length);
        return [.. rows.Select(r => r.Offline ? $"{r.Name.PadRight(name)}  not answering" : $"{r.Name.PadRight(name)}  ctx {r.Context.PadLeft(context)}  out {r.Output.PadLeft(output)}  {r.Images,-9}  {r.Id}".TrimEnd())];
    }

    /// <summary>One row of the session list: title, agent and model joined by a dot, last use and size, then <paramref name="note"/>.</summary>
    internal static string SessionRow(SessionInfo s, string note) =>
        $"{s.DisplayTitle,-40} {s.LastAgent} · {s.LastModel}  {Timestamps.LocalShort(s.LastUsedAt)}  {s.MessageCount} msgs{note}";

    private static string Shorten(string text) => text.Length <= 70 ? text : text[..67] + "...";

    /// <summary>Enough of a prompt to recognise it: its first lines, clipped.</summary>
    private static string PromptExcerpt(string prompt)
    {
        const int MaxLines = 5, MaxChars = 400;
        string text = prompt.Replace("\r\n", "\n").Trim();
        string excerpt = string.Join('\n', text.Split('\n').Take(MaxLines));
        if (excerpt.Length > MaxChars)
        {
            excerpt = excerpt[..MaxChars];
        }

        return excerpt.Length < text.Length ? excerpt + " …" : excerpt;
    }

    /// <summary>Built-in commands, then the agent's skills as /name (a skill named like a command is only reachable through the tool).</summary>
    private IEnumerable<SlashCommand> CompletionEntries() =>
        Commands.Concat((_host.Session?.Agent.Skills.Skills ?? [])
            .Where(s => !Commands.Any(c => c.Name.Equals("/" + s.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(s => new SlashCommand("/" + s.Name, "skill: " + Shorten(s.Description))));

    /// <summary>The console commands of <paramref name="session"/>, carried out by this window; <paramref name="typed"/> when the text was typed in the input box (its image markers apply).</summary>
    private ConsoleCommands TableFor(AgentSession session, bool typed) =>
        new(session, () => _host.Running, (text, _) => Task.FromResult(RemoteSend(session, text, fromInputBox: typed)), StartRun);

    /// <summary>The console commands as a slash command in the input box runs them.</summary>
    private ConsoleCommands TypedTable() => TableFor(_host.Session!, typed: true);

    /// <summary>Starts the run of <c>compact</c>, <c>continue</c>, <c>review</c> or <c>goal</c> on this window's turn owner and shows that it works.</summary>
    private void StartRun(SessionCommand command)
    {
        var controller = _host.Controller!;
        switch (command)
        {
            case CompactNow:
                SetWorking(true, "Compacting…");
                controller.Execute(command);
                Watch(controller.CurrentRun!);
                break;
            case ContinueRun:
                controller.Execute(command);
                SetWorking(true, "Working…");
                Watch(controller.CurrentRun!);
                break;
            case ReviewNow:
                SetWorking(true, "Reviewing…");
                controller.Execute(command);
                Watch(controller.CurrentRun!);
                break;
            case GoalNow goal:
                _builder.User(goal.Text);
                _transcript.Changed();
                SetWorking(true, "Working…");
                controller.Execute(command);
                Watch(controller.CurrentRun!);
                break;
            default:
                throw new SessionException($"The window does not start {command.GetType().Name} from a command.");
        }
    }

    /// <summary>Shows what a command did, as its slash command does (undo, which puts the prompt in the input box, is shown by its callers).</summary>
    private void Present(string name, CommandResult result)
    {
        switch (name)
        {
            case "clear":
                ShowSession();
                break;
            case "compact" or "continue" or "review":
                break;
            case "goal":
                if (result.Delivery is null)
                {
                    Notice(result.Text);
                    UpdateInfo();
                }

                break;
            case "cd":
                Notice(result.Text);
                ShowFolder();
                UpdateInfo();
                break;
            case "agent" or "model" or "effort" or "loop":
                Notice(result.Text);
                UpdateInfo();
                break;
            case "title" or "mcp":
                Notice(result.Text);
                break;
        }
    }

    /// <summary>`/skill-name [text]` sends one user message: the skill's instructions, then the text.</summary>
    private bool RunSkill(string name, string arg)
    {
        if (_host.Session is not { } session || session.Agent.Skills.Find(name.TrimStart('/')) is null)
        {
            return false;
        }

        if (session.FolderMissing)
        {
            OfferMove(session);
            return true;
        }

        // Delivering a message completes at once on this thread, so a refusal is already the task's exception.
        if (TypedTable().Skill(name, arg, CancellationToken.None).Exception?.GetBaseException() is { } refusal)
        {
            throw refusal;
        }

        return true;
    }

    private void Command(string text)
    {
        string name = text.Split(' ', 2)[0].ToLowerInvariant();
        string arg = text.Contains(' ') ? text.Split(' ', 2)[1].Trim() : string.Empty;
        try
        {
            switch (name)
            {
                case "/help":
                    Notice(string.Join("\n", Commands.Select(c => $"{c.Name,-10} {c.Help}")) + "\n\n" + Keys);
                    break;
                case "/agent":
                    SwitchAgent(arg);
                    break;
                case "/model":
                    SwitchModel(arg);
                    break;
                case "/providers":
                    ManageProviders();
                    break;
                case "/effort":
                    SetEffort(arg);
                    break;
                case "/new":
                    NewSession();
                    break;
                case "/clear":
                    ClearSession();
                    break;
                case "/undo":
                    Undo();
                    break;
                case "/continue":
                    Continue();
                    break;
                case "/cd":
                    ChangeFolder(arg);
                    break;
                case "/sessions":
                    ShowSessions(_host.Session!.WorkingFolder);
                    break;
                case "/projects":
                    ShowProjects();
                    break;
                case "/resume":
                    ResumeSession(arg);
                    break;
                case "/title" when arg.Length > 0:
                    Rename(arg);
                    break;
                case "/compact":
                    Compact();
                    break;
                case "/review" when arg.Length > 0:
                    Review(arg);
                    break;
                case "/goal":
                    Goal(arg);
                    break;
                case "/loop":
                    Present("loop", TypedTable().Loop(arg));
                    break;
                case "/export":
                    Export(arg);
                    break;
                case "/expand":
                    _transcript.SetAllExpanded(true);
                    break;
                case "/collapse":
                    _transcript.SetAllExpanded(false);
                    break;
                case "/copy":
                    CopyLastAnswer();
                    break;
                case "/mcp":
                    Mcp(arg);
                    break;
                case "/exit" or "/quit":
                    Exit();
                    break;
                case "/title" or "/review":
                    Notice($"{name} needs an argument: {Commands.Single(c => c.Name == name).Help}");
                    break;
                default:
                    if (!RunSkill(name, arg))
                    {
                        Notice($"Unknown command {name}. /help lists them; start with a space to send text that begins with /.");
                    }

                    break;
            }
        }
        catch (Exception e) when (e is SessionException or ConfigException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Notice(e.Message, error: true);
        }
    }

    private void ClearSession()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;
        if (!Dialogs.Confirm(_app, "Clear session", $"Delete all {session.MessageCount} messages of this session?\nThis can't be undone. The session keeps its id and title.", "Clear"))
        {
            return;
        }

        bool hadGoal = session.Goal is not null;
        var scheduled = session.Schedule;
        Present("clear", TypedTable().Clear());
        if (hadGoal)
        {
            Notice("goal removed");
        }

        if (scheduled.Count > 0)
        {
            Notice($"Removed from the schedule: {string.Join("; ", scheduled.Select(e => e.Summary))}.");
        }
    }

    private void Undo()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;
        if (session.LastTurn() is not { } turn)
        {
            Notice("Nothing to undo.");
            return;
        }
        string question = turn.MessageCount switch
        {
            0 => "Go back to this prompt? It was never stored, so no messages are removed.",
            1 => "Go back to this prompt, removing 1 message?",
            _ => $"Go back to this prompt, removing {turn.MessageCount} messages?",
        };
        if (!Dialogs.Confirm(_app, "Undo", $"{question}\n\n{PromptExcerpt(turn.Prompt)}", "Undo"))
        {
            return;
        }

        var undone = TypedTable().Undo().Undone!;
        ShowSession();
        _input.Text = undone.Prompt;
        _input.CaretOffset = _input.Text.Length;
        Notice($"Undid the last turn; its prompt is back in the input box. File changes are not reverted.{undone.ChangedFilesNote}");
    }

    private void Continue()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;
        if (session.FolderMissing)
        {
            _refused = true;
            OfferMove(session);
            return;
        }
        Present("continue", TypedTable().Continue());
    }

    private bool RefuseWhileRunning()
    {
        if (!_host.Running)
        {
            return false;
        }

        _refused = true;
        Notice("A run is in progress; wait, or press Esc twice to cancel.");
        return true;
    }

    /// <summary>The agents in the order the picker lists them (and Tab cycles through them).</summary>
    private List<string> AgentNames() => [.. _host.Config.Agents.Values.OrderBy(a => a.Name).Select(a => a.Name)];

    /// <summary>Tab and Shift+Tab: switches to the next or previous agent as <c>/agent</c> does, between turns only.</summary>
    private void CycleAgent(int direction)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;
        if (session.ParentSessionId is not null)
        {
            Notice("This session was started by another; its agent can't be switched.");
            return;
        }
        string next = AgentCycle.Next(AgentNames(), session.Agent.Name, direction);
        if (next == session.Agent.Name)
        {
            return;
        }

        // A key has no command line to report a failure on: an agent that can't be loaded is a notice and the session stays as it was.
        try
        {
            SwitchAgent(next);
        }
        catch (Exception e) when (e is SessionException or ConfigException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Notice($"Can't switch to agent {next}: {e.Message}", error: true);
        }
    }

    private void SwitchAgent(string name)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        if (name.Length == 0)
        {
            var session = _host.Session!;
            var menu = new AgentDialogs(
                _app,
                () => _host.Config,
                session,
                text =>
                {
                    Notice(text);
                    Dialogs.Choose(_app, "Agent", text, "OK");
                },
                _host.ReloadConfig,
                () =>
                {
                    _host.Controller!.Execute(new ReloadAgent());
                    Notice($"The tools of agent {session.Agent.Name} changed: they apply from the next request, and the prompt cache starts over.");
                    UpdateInfo();
                });
            if (menu.Menu() is not { } picked)
            {
                return;
            }

            name = picked;
        }
        Present("agent", TypedTable().SwitchAgent(name));
    }

    /// <summary>What the server said about the model in use, for the picker's row of it.</summary>
    private (int? Context, bool? Vision) DetectedForPicker(string name)
    {
        var session = _host.Session!;
        return name == session.Model.Name ? (session.ContextWindow, session.VisionSource == "default" ? null : session.Vision) : (null, null);
    }

    /// <summary>The levels a model offers are what its server reports, so they are read after the server has answered (a bounded wait; Esc skips it).</summary>
    private bool AwaitLoadedModel()
    {
        var session = _host.Session!;
        if (session.LoadedModelLookup.IsCompleted)
        {
            return true;
        }

        return Dialogs.Wait(_app, "Model", "Asking the server what it has loaded… (Esc skips)", async ct =>
        {
            await session.LoadedModelLookup.WaitAsync(ct);
            return true;
        }).Finished;
    }

    private void SwitchModel(string name)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        // Provider files may have been edited by hand since they were read.
        _host.ReloadConfig();
        bool picked = name.Length == 0;
        if (picked)
        {
            AskSingleProviders();
            var models = PickerOrder(_host.Config.App);
            if (models.Count == 0)
            {
                Notice("No enabled models. /providers adds or enables one.");
                return;
            }
            var pick = Dialogs.Pick(
                _app,
                "Model",
                "Enter switches (enabled models only). Esc closes.",
                ModelRows(_host.Config.App, models, DetectedForPicker),
                selected: models.FindIndex(m => _host.Config.App.SameModel(m, _host.Session!.Model.Name)));
            if (pick is null)
            {
                Notice(ConsoleCommands.ModelSummary(_host.Session!));
                return;
            }
            name = models[pick.Value.Index];
        }
        TypedTable().SwitchModel(name);
        if (picked)
        {
            AwaitLoadedModel();
        }

        // A model with reasoning levels asks for one, since the right level depends on the model.
        if (picked && _host.Session!.ReasoningLevelNames?.ToList() is { Count: > 0 } levels
            && Dialogs.Pick(_app, "Reasoning effort", $"{name}: Enter sets the level. Esc keeps {_host.Session.EffectiveEffort ?? "its default"}.", levels, selected: Math.Max(0, levels.IndexOf(_host.Session.EffectiveEffort ?? string.Empty))) is { } level)
        {
            TypedTable().SetEffort(levels[level.Index]);
        }

        Notice(ConsoleCommands.ModelSummary(_host.Session!));
        UpdateInfo();
    }

    /// <summary>Asks the server of every <c>single</c> provider what it has loaded, so each picker row is current (a bounded wait; Esc skips it).</summary>
    private void AskSingleProviders()
    {
        var app = _host.Config.App;
        if (!app.Providers.Values.Any(p => p.Type == ProviderType.Single))
        {
            return;
        }

        Dialogs.Wait(_app, "Model", "Asking the servers what they have loaded… (Esc skips)", async ct =>
        {
            await SingleModel.ProbeAllAsync(app, new ProviderFactory(app, _host.Http), ct);
            return true;
        });
    }

    private void ManageProviders()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        new ProviderDialogs(
            _app,
            _host.Config.Paths,
            _host.Http,
            text =>
            {
                Notice(text);
                Dialogs.Choose(_app, "Providers", text, "OK");
            },
            () =>
            {
                _host.ReloadConfig();
                UpdateInfo();
            }).Menu();
    }

    private void SetEffort(string level)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;

        // Skipped, the wait would otherwise be made again, without a dialog, when the level is checked.
        if (!AwaitLoadedModel())
        {
            Notice("The server has not said which reasoning levels the model has; try again.");
            return;
        }
        if (level.Length == 0)
        {
            var levels = session.ReasoningLevelNames?.ToList() ?? [];
            if (levels.Count == 0)
            {
                Notice($"{session.Model.Name} has no reasoning levels.");
                return;
            }
            var pick = Dialogs.Pick(_app, "Reasoning effort", "Enter sets. Esc closes.", levels, selected: levels.IndexOf(session.EffectiveEffort ?? string.Empty));
            if (pick is null)
            {
                return;
            }

            level = levels[pick.Value.Index];
        }
        Present("effort", TypedTable().SetEffort(level));
    }

    private void ChangeFolder(string folder)
    {
        if (folder.Length > 0 && RefuseWhileRunning())
        {
            return;
        }

        Present("cd", TypedTable().ChangeFolder(folder));
    }

    private void NewSession()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var current = _host.Session!;
        _host.OpenNew(current.WorkingFolder, current.Agent.Name, current.Model.Name);
        ShowSession();
        Start("startup");
    }

    /// <summary><c>/resume &lt;id&gt;</c> opens that session; without an id, the most recently used other session of this folder.</summary>
    private void ResumeSession(string id)
    {
        if (id.Length > 0)
        {
            OpenSession(id);
            return;
        }
        var current = _host.Session!;
        var latest = _host.Store.ListSessions(current.WorkingFolder).Where(s => s.Id != current.Id).OrderByDescending(s => s.LastUsedAt).FirstOrDefault();
        if (latest is null)
        {
            Notice($"No other session in {current.WorkingFolder}.");
        }
        else
        {
            OpenSession(latest.Id);
        }
    }

    private void OpenSession(string id)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        if (_host.Session?.Id == id)
        {
            return;
        }

        if (OpenElsewhere(id) is { } refusal)
        {
            Notice(refusal, error: true);
            return;
        }
        try
        {
            // A session whose agent file is gone opens with the agent that is selected now.
            _host.Open(id, fallbackAgent: _host.Session?.Agent.Name);
        }
        catch (Exception e) when (e is SessionException or ConfigException)
        {
            // The id may not exist, or the stored model may be gone from the config: the current session stays open.
            Notice($"Can't open session {id}: {e.Message}", error: true);
            return;
        }
        ShowSession();
        Start("resume");
    }

    /// <summary>The refusal for a session another kc has open, or null when its lock is free.</summary>
    private string? OpenElsewhere(string id) => SessionLock.Refusal(_host.Config.Paths, _host.Store, id);

    /// <summary>The picker note for a session open in another kc. Only sessions that record a live process are probed.</summary>
    private string OpenInOtherKc(SessionInfo s) =>
        s.LivePid is { } pid && SessionLock.IsHeld(_host.Config.Paths.SessionLogDir(s.Id)) ? $"  open in another kc (pid {pid})" : string.Empty;

    private void ShowSessions(string folder)
    {
        // Deleting is often done several in a row, or on the way to the session that is wanted: the list stays up after a delete.
        int selected = 0;
        while (true)
        {
            var sessions = _host.Store.ListSessions(folder);
            if (sessions.Count == 0)
            {
                Notice($"No sessions in {folder}.");
                return;
            }
            var rows = sessions.Select(s => SessionRow(s, s.Id == _host.Session?.Id ? "  (open)" : OpenInOtherKc(s))).ToList();
            var pick = Dialogs.Pick(
                _app,
                $"Sessions in {folder}",
                "Enter opens · d deletes · m moves · Esc closes",
                rows,
                new Dictionary<char, string> { ['d'] = "delete", ['m'] = "move" },
                Math.Min(selected, sessions.Count - 1));
            if (pick is not { } chosen)
            {
                return;
            }

            selected = chosen.Index;
            var session = sessions[chosen.Index];
            switch (chosen.Action)
            {
                case "open":
                    OpenSession(session.Id);
                    return;
                case "delete":
                    if (session.Id == _host.Session?.Id)
                    {
                        Notice("This session is open; open another one (or /new) before deleting it.");
                        continue;
                    }
                    if (!Dialogs.Confirm(_app, "Delete session", $"Delete \"{session.DisplayTitle}\" ({session.Id}, {session.MessageCount} messages)?\nThis can't be undone.", "Delete"))
                    {
                        continue;
                    }

                    _host.Admin.Delete(session.Id);
                    Notice($"Deleted session {session.Id}.");
                    continue;
                case "move":
                    if (Dialogs.Ask(_app, "Move session", $"Move \"{session.DisplayTitle}\" to which folder?", folder) is { } target)
                    {
                        MoveSession(session.Id, target);
                    }

                    return;
            }
        }
    }

    private void MoveSession(string id, string folder)
    {
        try
        {
            string target = SessionAdmin.ExistingFolder(folder);
            bool isOpen = _host.Session?.Id == id;
            if (isOpen && RefuseWhileRunning())
            {
                return;
            }

            if (!isOpen)
            {
                Notice($"Moved session {id} to {_host.Admin.Move(id, target)}.");
                return;
            }

            // The open session holds its own lock, so it is closed for the move and opened again after it.
            var open = _host.Session!;
            string agent = open.Agent.Name, model = open.Model.Name;
            _host.Close();
            try
            {
                // One in which nothing was sent is deleted on close: there is nothing left to move.
                if (_host.Store.GetSession(id) is not null)
                {
                    Notice($"Moved session {id} to {_host.Admin.Move(id, target)}.");
                }
            }
            finally
            {
                Reopen(id, target, agent, model);
            }
        }
        catch (SessionException e)
        {
            Notice(e.Message, error: true);
        }
    }

    /// <summary>Reopens a session closed for a move. One in which nothing was sent is deleted on close, so a new session starts in its place.</summary>
    private void Reopen(string id, string folder, string agent, string model)
    {
        try
        {
            if (_host.Store.GetSession(id) is not null)
            {
                _host.Open(id);
                ShowSession();
                return;
            }
        }
        catch (Exception e) when (e is SessionException or ConfigException)
        {
            Notice($"Can't reopen session {id}: {e.Message}", error: true);
        }
        _host.OpenNew(folder, agent, model);
        ShowSession();
        Start("startup");
    }

    private void ShowProjects()
    {
        var projects = _host.Store.ListProjects();
        if (projects.Count == 0)
        {
            Notice("No sessions yet.");
            return;
        }
        var rows = projects.Select(p => $"{p.Folder,-60} {p.Sessions,4} sessions  {Timestamps.LocalShort(p.LastUsedAt)}{(Directory.Exists(p.Folder) ? string.Empty : "  missing")}").ToList();
        var pick = Dialogs.Pick(
            _app,
            "Projects",
            "Enter shows its sessions · r re-points the folder · d deletes all its sessions · Esc closes",
            rows,
            new Dictionary<char, string> { ['r'] = "repoint", ['d'] = "delete" });
        if (pick is not { } chosen)
        {
            return;
        }

        var project = projects[chosen.Index];
        switch (chosen.Action)
        {
            case "open":
                ShowSessions(project.Folder);
                break;
            case "repoint":
                if (Dialogs.Ask(_app, "Re-point folder", $"New path for {project.Folder} (all {project.Sessions} sessions move):", project.Folder) is not { } target)
                {
                    return;
                }

                string to = SessionAdmin.ExistingFolder(target);
                bool openHere = _host.Session is { } s && Folders.Key(s.WorkingFolder) == Folders.Key(project.Folder);
                if (openHere && RefuseWhileRunning())
                {
                    return;
                }

                if (!openHere)
                {
                    var (movedElsewhere, _) = _host.Admin.MoveProject(project.Folder, to);
                    Notice($"Moved {movedElsewhere} sessions from {project.Folder} to {to}.");
                    break;
                }

                // The open session holds its own lock, so it is closed for the move and opened again after it.
                var here = _host.Session!;
                string reopen = here.Id, agent = here.Agent.Name, model = here.Model.Name;
                _host.Close();
                try
                {
                    var (moved, _) = _host.Admin.MoveProject(project.Folder, to);
                    Notice($"Moved {moved} sessions from {project.Folder} to {to}.");
                }
                finally
                {
                    Reopen(reopen, to, agent, model);
                }
                break;
            case "delete":
                if (_host.Session is { } open && Folders.Key(open.WorkingFolder) == Folders.Key(project.Folder))
                {
                    Notice("The open session belongs to this folder; open a session elsewhere before deleting them all.");
                    return;
                }
                if (!Dialogs.Confirm(_app, "Delete sessions", $"Delete all {project.Sessions} sessions of {project.Folder}?\nThis can't be undone.", "Delete all"))
                {
                    return;
                }

                var (deleted, skipped) = _host.Admin.DeleteProject(project.Folder);
                foreach (var id in skipped)
                {
                    Notice($"Skipped {id}: open in another kc.", error: true);
                }

                Notice($"Deleted {deleted} sessions of {project.Folder}.");
                break;
        }
    }

    private void Rename(string title)
    {
        Present("title", TypedTable().Title(title));
    }

    private void Compact()
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        Present("compact", TypedTable().Compact());
    }

    private void Review(string text)
    {
        if (RefuseWhileRunning())
        {
            return;
        }

        var session = _host.Session!;
        if (session.FolderMissing)
        {
            _refused = true;
            OfferMove(session);
            return;
        }

        Present("review", TypedTable().Review(text));
    }

    private void Goal(string text)
    {
        var session = _host.Session!;
        if (text.Length > 0)
        {
            if (RefuseWhileRunning())
            {
                return;
            }

            if (session.FolderMissing)
            {
                _refused = true;
                OfferMove(session);
                return;
            }
        }

        Present("goal", TypedTable().Goal(text));
    }

    private void Export(string file)
    {
        var session = _host.Session!;
        string path = Path.GetFullPath(file.Length > 0 ? file : $"kc-export-{session.Id}.json", session.FolderMissing ? Directory.GetCurrentDirectory() : session.WorkingFolder);
        string json = SessionExporter.ExportText(_host.Store, session.Id);
        File.WriteAllText(path, json + "\n", new UTF8Encoding(false));
        Notice($"Exported the session to {path}.");
    }

    private void CopyLastAnswer()
    {
        var last = _host.Session!.LastAnswer();
        bool ok = last is not null && CopyToClipboard(last);
        Notice(ok ? "Copied the last answer." : "Nothing to copy.");
    }

    private void Mcp(string arg)
    {
        var session = _host.Session!;
        if (arg.Equals("reconnect", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("reconnect ", StringComparison.OrdinalIgnoreCase))
        {
            string server = arg["reconnect".Length..].Trim();
            if (server.Length == 0)
            {
                Notice("Usage: /mcp reconnect <server>");
                return;
            }
            if (RefuseWhileRunning())
            {
                return;
            }

            Notice($"Reconnecting {server}…");
            var commands = TypedTable();
            _ = Task.Run(async () =>
            {
                string message;
                try
                {
                    message = (await commands.Mcp("reconnect", server, CancellationToken.None)).Text;
                }
                catch (Exception e)
                {
                    message = $"Reconnecting {server} failed: {e.Message}";
                }
                _app.Invoke(() => Notice(message));
            });
            return;
        }
        if (arg.Length > 0)
        {
            Notice("Usage: /mcp, or /mcp reconnect <server>");
            return;
        }
        if (RefuseWhileRunning())
        {
            return;
        }

        new McpDialogs(
            _app,
            _host.Config.Paths,
            session,
            TypedTable(),
            text =>
            {
                Notice(text);
                Dialogs.Choose(_app, "MCP servers", text, "OK");
            },
            () => _host.ReloadConfig()).Menu();
    }

    private void Exit()
    {
        if (_host.Controller is not { Running: true } controller)
        {
            _app.RequestStop();
            return;
        }

        // Let the cancelled run unwind (it saves its state) before the session closes; give up after 5 s.
        controller.Execute(new CancelRun());
        _state.Text = "Stopping…";
        _ = Task.WhenAny(controller.CurrentRun!, Task.Delay(TimeSpan.FromSeconds(5)))
            .ContinueWith(_ => _app.Invoke(() => _app.RequestStop()), TaskScheduler.Default);
    }

    public sealed record SlashCommand(string Name, string Help);
}
