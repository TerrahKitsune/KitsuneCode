using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Editor = Terminal.Gui.Editor.Editor;

namespace KitsuneCode.Cli.Ui;

/// <content>
/// The full-screen chat: transcript, input bar (Enter sends, Shift+Enter adds a line, grows to 8 lines), spinner,
/// Esc-Esc cancel, status line (agent · model · effort · context tokens · context % · session output) and slash
/// commands with completion.
/// </content>
internal sealed partial class ChatWindow : Window
{
    internal static readonly TimeSpan BriefNote = TimeSpan.FromSeconds(2);

    private const int MaxInputLines = 8;
    private const int StateColumn = 2;

    /// <summary>Why a view field is not disposed by name: <c>Add</c> makes it a subview, and <c>View.Dispose</c> disposes the subviews.</summary>
    private const string DisposedAsSubview = "Added to the window as a subview, so the window's View.Dispose disposes it.";

    private static readonly Terminal.Gui.Drawing.Attribute OfflineInk = new(new Color(255, 110, 110), Color.Black);

    /// <summary>Commands that can't run without an argument: Enter on them fills in the name and waits for the rest.</summary>
    private static readonly string[] NeedsArgument = ["/title", "/review"];

    private readonly IApplication _app;
    private readonly SessionHost _host;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly TranscriptView _transcript = new();

    private readonly TranscriptBuilder _builder;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Editor _input = new() { Multiline = true, WordWrap = true };

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly View _inputFrame;

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly ListView _completions = new() { Visible = false, CanFocus = false };

    private readonly ObservableCollection<string> _completionItems = [];

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly SpinnerView _spinner = new() { Visible = false };

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _state = new() { Text = "Ready", HotKeySpecifier = NoHotKey.Specifier };

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _info = new() { HotKeySpecifier = NoHotKey.Specifier };

    // ---- agent colour
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _agentName = new() { HotKeySpecifier = NoHotKey.Specifier };

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _modelName = new() { HotKeySpecifier = NoHotKey.Specifier };

    private readonly Scheme _offlineScheme = new(OfflineInk);

    // ---- the account's balance
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _balance = new() { HotKeySpecifier = NoHotKey.Specifier };

    private readonly TurnActivity _activity = new();

    private DateTime _escArmedUntil = DateTime.MinValue;
    private long _sessionOutputTokens;

    /// <summary>The model the balance was last read for, so a switch reads it again; a session that starts clears it.</summary>
    private string? _balanceModel;

    /// <summary>The provider whose account the bar shows; null when the model's provider has no account reader.</summary>
    private string? _balanceProvider;
    private AccountBalance? _shownBalance;
    private int _balanceReads;
    private string? _note;
    private string _stateUnderNote = string.Empty;
    private bool _noteCoversActivity;
    private int _noteShown;

    private bool _completionMoved;

    /// <summary>Rows of the status bar: one while the state and the agent, model and usage fit side by side, else two.</summary>
    private int _statusRows = 1;

    /// <summary>Set by a command that refused to run, so its text stays in the box.</summary>
    private bool _refused;

    public ChatWindow(IApplication app, SessionHost host, UiSink sink)
    {
        _app = app;
        _host = host;
        _builder = new TranscriptBuilder(_transcript.Blocks) { ShowReasoning = () => _host.Session?.Agent.Config.ShowReasoning ?? false };
        sink.Target = OnEvent;
        BorderStyle = LineStyle.Rounded;

        _transcript.X = 0;
        _transcript.Y = 0;
        _transcript.Width = Dim.Fill();
        _transcript.Height = Dim.Fill(3);
        _inputFrame = new View { X = 0, Y = Pos.AnchorEnd(3), Width = Dim.Fill(), Height = 2, BorderStyle = LineStyle.Single, CanFocus = true };
        _inputFrame.Border!.Thickness = new Thickness(0, 1, 0, 0);
        _input.X = 2;
        _input.Y = 0;
        _input.Width = Dim.Fill();
        _input.Height = Dim.Fill();
        _inputFrame.Add(new Label { Text = "> ", X = 0, Y = 0 }, _input);
        _completions.SetSource(_completionItems);
        _completions.X = 2;
        _completions.Width = Dim.Fill(2);

        _spinner.X = 0;
        _spinner.Y = Pos.AnchorEnd(1);
        _spinner.Style = new SpinnerStyle.Dots();
        _state.X = StateColumn;
        _state.Y = Pos.AnchorEnd(1);
        _balance.X = Pos.AnchorEnd();
        _balance.Y = Pos.AnchorEnd(1);
        _info.X = Pos.Left(_balance) - Pos.Func(_ => _info.Text.Length);
        _info.Y = Pos.AnchorEnd(1);
        _modelName.X = Pos.Left(_info) - Pos.Func(_ => _modelName.Text.Length);
        _modelName.Y = Pos.AnchorEnd(1);
        _agentName.X = Pos.Left(_modelName) - Pos.Func(_ => _agentName.Text.Length);
        _agentName.Y = Pos.AnchorEnd(1);
        _children.X = 2;
        _children.Y = Pos.AnchorEnd(1);
        Add(_transcript, _inputFrame, _completions, _spinner, _state, _agentName, _modelName, _info, _balance, _children);
        foreach (var label in new View[] { _state, _agentName, _modelName, _info, _balance })
        {
            label.TextChanged += (_, _) => FitStatusLine();
        }

        ViewportChanged += (_, _) => FitStatusLine();
        StartChildrenLine();
        StartScheduleTimer();

        _input.KeyDown += OnInputKey;
        _input.ContentChanged += (_, _) =>
        {
            HistoryEdited();
            ResizeInput();
            UpdateCompletions();
        };
        _app.Paste += (_, e) =>
        {
            if (Dialogs.HandlePaste(e.Text))
            {
                e.Handled = true;
                return;
            } // a dialog is open: the paste is its own
            if (!_input.HasFocus)
            {
                return;
            }

            TerminalPaste(e.Text);
            e.Handled = true;
        };
        _transcript.Copied = text =>
        {
            bool ok = CopyToClipboard(text);
            ShowBriefly(ok ? $"Copied {text.Length} chars" : "Copy failed");
        };
        _input.SetFocus();
    }

    public TranscriptView Transcript => _transcript;
    public Editor Input => _input;
    public string State => _state.Text;
    public string? AgentName => _host.Session?.Agent.Name;

    /// <summary>The model's name in the status bar, and whether it is shown in red (a <c>single</c> provider whose server does not answer). For tests.</summary>
    public (string Text, bool Red) ShownModel => (_modelName.Text, _modelName.GetScheme() == _offlineScheme);

    /// <summary>The colour the window frame and the agent name have now, or null for the plain look. For tests.</summary>
    public (byte R, byte G, byte B)? AppliedColor { get; private set; }

    /// <summary>The balance part of the status bar, and whether it is red (not enough for calls). For tests.</summary>
    public (string Text, bool Red) ShownBalance => (_balance.Text, _balance.GetScheme() == _offlineScheme);

    // ---- clipboard

    /// <summary>Puts text on the clipboard; over SSH on the clipboard of the terminal the person is using.</summary>
    public bool CopyToClipboard(string text)
    {
        if (RemoteClipboard.IsRemoteSession() && _app.Driver is { } driver)
        {
            driver.WriteRaw(RemoteClipboard.Osc52(text));
            return true;
        }

        return _app.Clipboard is { } clipboard && clipboard.TrySetClipboardData(text);
    }

    // ---- session

    /// <summary>Shows the current session: its stored transcript (blocks collapsed), and a notice for a missing folder.</summary>
    public void ShowSession()
    {
        var session = _host.Session!;
        _transcript.Blocks.Clear();
        _builder.Restore(session.Messages);
        _sessionOutputTokens = _host.Store.Usage(session.Id).Sum(u => u.OutputTokens);
        _builder.Notice($"Session {session.Id} in {session.WorkingFolder}{(session.MessageCount > 0 ? $" — {session.Info.DisplayTitle}" : string.Empty)}. /help for commands.");
        ShowFolder();
        _transcript.Changed();

        // A session that starts reads the balance again, even on the model the last one had.
        _balanceModel = null;
        UpdateInfo();

        // A single provider's model is named once its server has answered.
        if (!session.LoadedModelLookup.IsCompleted)
        {
            session.LoadedModelLookup.ContinueWith(_ => _app.Invoke(UpdateInfo), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        if (session.FolderMissing)
        {
            OfferMove(session);
        }
    }

    /// <summary>Starts the SessionStart hooks (source startup or resume). Called directly, not through a task, so a run that begins next already finds them pending and waits for them.</summary>
    public void Start(string source)
    {
        _host.Session!.StartAsync(source, CancellationToken.None).ContinueWith(
            hooks => _app.Invoke(() => Notice($"SessionStart hooks failed: {hooks.Exception!.GetBaseException().Message}", error: true)),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>
    /// How much of the last request's prompt the provider read from its cache, for the status bar; empty when it said nothing about a cache.
    /// A provider that reports only reads says nothing on a miss, so a request with no read and no write shows nothing rather than 0%.
    /// </summary>
    internal static string CacheShare(Core.Storage.UsageRecord? last) =>
        last is null || last.PromptTokens <= 0 || (last.CachedTokens == 0 && last.CacheWriteTokens is null)
            ? string.Empty
            : $" · cache {Math.Floor(100.0 * last.CachedTokens / last.PromptTokens):0}%";

    /// <summary>The model's speed for the status bar: <c>~</c> marks a reply still streaming, whose figure is an estimate. Empty when there is none.</summary>
    internal static string SpeedText(Core.Agent.OutputSpeed? speed) =>
        speed is { } s
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" · {(s.Live ? "~" : string.Empty)}{s.TokensPerSecond:0.0} tok/s")
            : string.Empty;

    protected override bool OnKeyDown(Key key)
    {
        if (key == Key.Esc)
        {
            if (_transcript.HasFocus)
            {
                _input.SetFocus();
                SetNeedsDraw();
                return true;
            } // Esc leaves the transcript
            if (_completions.Visible)
            {
                _input.Text = string.Empty;
                return true;
            }
            if (!_host.Running)
            {
                return true; // nothing to cancel; Esc never quits
            }

            if (DateTime.Now <= _escArmedUntil)
            {
                CancelRunNow();
                return true;
            }
            _escArmedUntil = DateTime.Now.AddSeconds(2);
            _state.Text = "Press Esc again to cancel";
            _app.AddTimeout(TimeSpan.FromSeconds(2), () =>
            {
                if (_host.Running && DateTime.Now > _escArmedUntil)
                {
                    _state.Text = _activity.Text;
                }

                return false;
            });
            return true;
        }
        if (key == Key.T.WithCtrl)
        {
            if (_transcript.HasFocus)
            {
                _input.SetFocus();
            }
            else
            {
                _transcript.SetFocus();
            }

            SetNeedsDraw();
            return true;
        }
        if (key == Key.Tab || key == Key.Tab.WithShift)
        {
            CycleAgent(key == Key.Tab ? +1 : -1);
            return true;
        }
        if (key == Key.C.WithCtrl && _transcript.HasSelection)
        {
            _transcript.CopySelection();
            return true;
        }
        return base.OnKeyDown(key);
    }

    /// <summary>The title names the session's folder, so a /cd shows at a glance, its goal, when it has one, and when the next scheduled turn runs.</summary>
    private void ShowFolder()
    {
        var session = _host.Session!;
        string goal = session.Goal is { } text ? $"  goal: {Shorten(text.ReplaceLineEndings(" "))}" : string.Empty;
        string title = $"KitsuneCode — {session.WorkingFolder}{goal}{NextInTitle(session)}  (Tab: agent · Ctrl+T: transcript · /help)";
        if (Title != title)
        {
            Title = title;
        }
    }

    private void OfferMove(AgentSession session)
    {
        _builder.Notice($"This session's folder {session.WorkingFolder} no longer exists. It is read-only until it is moved.", error: true);
        _transcript.Changed();
        if (Dialogs.Ask(_app, "Folder missing", $"Move session {session.Id} to which folder?", Directory.GetCurrentDirectory()) is not { } folder || string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        MoveSession(session.Id, folder);
    }

    private void Notice(string text, bool error = false)
    {
        _builder.Notice(text, error);
        _transcript.Changed();
    }

    // ---- events
    private void OnEvent(SessionEvent e)
    {
        // The state line follows the turn only while it shows the turn: a note, a cancel or a compaction keeps its own text.
        string shown = _activity.Text;
        if (_spinner.Visible && _activity.Apply(e) && _state.Text == shown)
        {
            _state.Text = _activity.Text;
        }

        switch (e)
        {
            case UsageReported u:
                _sessionOutputTokens += u.Usage.OutputTokens;
                break;
            case RunDone done:
                SetWorking(false, done.Finish switch { "cancelled" => "Cancelled", "error" => "Failed", "limit" => "Stopped at a limit", "context" => "Context full", "paused" or "no answer" => "Goal paused", _ => "Ready" });
                if (done.Finish == "cancelled")
                {
                    Notice("⨯ Cancelled");
                }

                ReadBalance();
                break;
        }
        if (_builder.Apply(e))
        {
            _transcript.Changed();
        }

        UpdateInfo();
    }

    /// <summary>
    /// Colours the window frame and the agent's name in the status bar with the agent's <c>color</c>; no colour (or none valid) is the plain look.
    /// A terminal that can't show true colour gets the nearest colour it has.
    /// </summary>
    private void ApplyAgentColor()
    {
        AppliedColor = Core.Config.AgentColor.TryParse(_host.Session?.Agent.Config.Color, out var rgb) ? rgb : null;
        if (AppliedColor is { } c)
        {
            var color = new Color(c.R, c.G, c.B);
            var normal = GetAttributeForRole(VisualRole.Normal);
            Border!.View?.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(color, normal.Background)));
            _agentName.SetScheme(new Scheme(new Terminal.Gui.Drawing.Attribute(color, normal.Background)));
        }
        else
        {
            Border!.View?.SetScheme(null);
            _agentName.SetScheme(null);
        }
        SetNeedsDraw();
    }

    private void UpdateInfo()
    {
        if (_host.Session is not { } s)
        {
            return;
        }

        long context = s.ContextTokens;
        string percent = s.ContextWindow is { } window and > 0 ? $"{100.0 * context / window:0.0}%" : "?";
        string effort = s.EffectiveEffort is { } level ? $" · {level}" : string.Empty;
        ShowFolder();
        _agentName.Text = s.Agent.Name;
        _modelName.Text = $" · {s.Model.Name}";
        _modelName.SetScheme(s.ModelConfig.IsOffline ? _offlineScheme : null);
        _info.Text = $"{effort} · {context:N0} tok · {percent} ctx · {_sessionOutputTokens:N0} out{SpeedText(s.Speed)}{CacheShare(s.LastUsage)}";
        if (s.Model.Name != _balanceModel)
        {
            _balanceModel = s.Model.Name;
            ReadBalance();
        }
        _balance.Text = _balanceProvider == s.ModelConfig.Provider ? $" · {_shownBalance?.Text ?? "balance ?"} " : " ";
        _balance.SetScheme(_balanceProvider == s.ModelConfig.Provider && _shownBalance is { Available: false } ? _offlineScheme : null);
        ApplyAgentColor();
    }

    /// <summary>
    /// Reads the account of the session's provider in the background (one short request) and shows it when it arrives: at session start, on a
    /// model switch and after every turn, never during one. A balance that can't be read shows as <c>balance ?</c>; the reason goes to the log.
    /// </summary>
    private void ReadBalance()
    {
        if (_host.Session is not { } s)
        {
            return;
        }

        string provider = s.ModelConfig.Provider;
        var reader = _host.Config.App.Providers.TryGetValue(provider, out var config) ? _host.AccountReader(provider, config) : null;
        if (provider != _balanceProvider)
        {
            _shownBalance = null;
        }

        _balanceProvider = reader is null ? null : provider;
        if (reader is null)
        {
            return;
        }

        int read = ++_balanceReads;
        _ = Task.Run(async () =>
        {
            var (balance, problem) = await AccountReaders.TryReadAsync(reader, CancellationToken.None);
            if (problem is not null)
            {
                s.Log.Write($"could not read the balance of {provider}: {problem}");
            }

            _app.Invoke(() =>
            {
                if (read != _balanceReads)
                {
                    return;
                }

                _shownBalance = balance;
                UpdateInfo();
            });
        });
    }

    private void SetWorking(bool working, string text)
    {
        if (working)
        {
            _activity.Reset();
        }

        _spinner.Visible = working;
        _spinner.AutoSpin = working;
        _state.Text = text;
    }

    /// <summary>
    /// Shows <paramref name="note"/> in place of the state for a moment, then the state again unless it has changed meanwhile.
    /// A note over what the turn is doing gives way to what it is doing by then.
    /// </summary>
    private void ShowBriefly(string note)
    {
        // A second note while one is still up covers the same state as the first.
        if (_note is null || _state.Text != _note)
        {
            _stateUnderNote = _state.Text;
            _noteCoversActivity = _spinner.Visible && _state.Text == _activity.Text;
        }
        _state.Text = _note = note;
        int shown = ++_noteShown;
        _app.AddTimeout(BriefNote, () =>
        {
            if (shown != _noteShown)
            {
                return false;
            }

            if (_state.Text == note)
            {
                _state.Text = _noteCoversActivity && _spinner.Visible ? _activity.Text : _stateUnderNote;
            }

            _note = null;
            return false;
        });
    }

    // ---- input
    private void Insert(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int at = _input.CaretOffset;
        _input.Document!.Insert(at, text);
        _input.CaretOffset = at + text.Length;
    }

    private void OnInputKey(object? sender, Key key)
    {
        if (_completions.Visible && _historyAt < 0 && (key == Key.CursorUp || key == Key.CursorDown))
        {
            int count = _completionItems.Count;
            int index = (_completions.SelectedItem ?? 0) + (key == Key.CursorUp ? -1 : 1);
            _completions.SelectedItem = (index + count) % count;
            _completionMoved = true;
            key.Handled = true;
        }
        else if ((key == Key.CursorUp && HistoryUp()) || (key == Key.CursorDown && HistoryDown()))
        {
            key.Handled = true;
        }
        else if (key == Key.Backspace && RemoveMarkerBeforeCaret())
        {
            key.Handled = true;
        }
        else if (key == Key.Tab && _completions.Visible)
        {
            string chosen = _completionItems[_completions.SelectedItem ?? 0].Split(' ')[0];
            _input.Text = chosen + " ";
            _input.CaretOffset = _input.Text.Length;
            key.Handled = true;
        }
        else if (key == Key.Tab)
        {
            key.Handled = true;
            CycleAgent(+1);
        }
        else if (key == Key.Tab.WithShift)
        {
            key.Handled = true;
            CycleAgent(-1);
        }
        else if (key == Key.T.WithCtrl)
        {
            key.Handled = true;
            _transcript.SetFocus();
            SetNeedsDraw();
        }
        else if (key == Key.PageUp || key == Key.PageDown)
        {
            // The input keeps the focus; these scroll the transcript.
            key.Handled = true;
            _transcript.Scroll((key == Key.PageUp ? -1 : 1) * Math.Max(1, _transcript.Viewport.Height - 1));
        }
        else if (key == Key.Home.WithCtrl)
        {
            key.Handled = true;
            _transcript.ScrollToStart();
        }
        else if (key == Key.End.WithCtrl)
        {
            key.Handled = true;
            _transcript.ScrollToEnd();
        }
        else if (key == Key.Enter)
        {
            key.Handled = true;
            if (_completions.Visible)
            {
                TakeCompletion();
            }
            else
            {
                Submit();
            }
        }
        else if (key == Key.Enter.WithShift)
        {
            key.Handled = true;
            Insert("\n");
        }
        else if (key == Key.C.WithCtrl && _transcript.HasSelection)
        {
            // A transcript selection wins over the input box's own.
            key.Handled = true;
            _transcript.CopySelection();
        }
        else if (key == Key.V.WithCtrl)
        {
            key.Handled = true;
            if (_app.Clipboard is { } clipboard && clipboard.TryGetClipboardData(out var text) && !string.IsNullOrEmpty(text))
            {
                Insert(text);
            }
            else if (OperatingSystem.IsWindows())
            {
                _ = PasteImageAsync();
            }
            else
            {
                Notice("kc can't read the clipboard here (no xclip, xsel or wl-paste?). Paste with the terminal's own paste: Ctrl+Shift+V.");
            }
        }
        else if (key == Key.V.WithAlt)
        {
            key.Handled = true;
            _ = PasteImageAsync();
        }
    }

    /// <summary>
    /// Enter while the completion list shows takes the highlighted entry (the first unless the user moved, or the one typed in
    /// full) instead of sending the partial text: it runs at once, or for a command that needs an argument it fills in
    /// the name and a space.
    /// </summary>
    private void TakeCompletion()
    {
        string typed = _input.Text.Trim();
        string highlighted = _completionItems[_completions.SelectedItem ?? 0].Split(' ')[0];
        string chosen = !_completionMoved && _completionItems.Select(i => i.Split(' ')[0]).FirstOrDefault(n => n.Equals(typed, StringComparison.OrdinalIgnoreCase)) is { } exact ? exact : highlighted;
        if (NeedsArgument.Contains(chosen, StringComparer.OrdinalIgnoreCase))
        {
            _input.Text = chosen + " ";
            _input.CaretOffset = _input.Text.Length;
            return;
        }
        _input.Text = chosen;
        Submit();
    }

    /// <summary>Lines the input shows, wrapped lines included.</summary>
    private int InputLines()
    {
        int width = Math.Max(1, _input.Viewport.Width);
        return _input.Text.Replace("\r", string.Empty).Split('\n').Sum(l => Math.Max(1, (l.Length + width - 1) / width));
    }

    /// <summary>When the state would run into the agent, model and usage, the state moves to a row of its own above them.</summary>
    private void FitStatusLine()
    {
        int right = _agentName.Text.Length + _modelName.Text.Length + _info.Text.Length + _balance.Text.Length;
        int rows = StateColumn + _state.Text.Length + 1 + right > Viewport.Width ? 2 : 1;
        if (rows == _statusRows)
        {
            return;
        }

        _statusRows = rows;
        ResizeInput();
    }

    private void ResizeInput()
    {
        int lines = Math.Clamp(InputLines(), 1, MaxInputLines);

        // The children line, when there is one, takes the bottom row and everything else moves up by it.
        int below = _childrenRow;
        int status = _statusRows + below;
        _spinner.Y = Pos.AnchorEnd(status);
        _state.Y = Pos.AnchorEnd(status);
        _info.Y = Pos.AnchorEnd(1 + below);
        _balance.Y = Pos.AnchorEnd(1 + below);
        _agentName.Y = Pos.AnchorEnd(1 + below);
        _modelName.Y = Pos.AnchorEnd(1 + below);
        _inputFrame.Y = Pos.AnchorEnd(lines + 1 + status);
        _inputFrame.Height = lines + 1;
        _transcript.Height = Dim.Fill(lines + 1 + status);
        _completions.Y = Pos.AnchorEnd(lines + 1 + status + Math.Min(_completionItems.Count, 8));
        _transcript.Changed();
    }

    private void UpdateCompletions()
    {
        string text = _input.Text;
        bool show = text.StartsWith('/') && !text.Contains(' ') && !text.Contains('\n');
        _completionItems.Clear();
        if (show)
        {
            foreach (var c in CompletionEntries().Where(c => c.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)))
            {
                _completionItems.Add($"{c.Name,-12} {c.Help}");
            }
        }

        _completions.Visible = _completionItems.Count > 0;
        if (_completions.Visible)
        {
            _completions.Height = Math.Min(_completionItems.Count, 8);
            _completions.SelectedItem = 0;
            _completionMoved = false;
        }
        ResizeInput();
    }

    /// <summary>Esc-Esc: queued messages go back to the box and the run is cancelled.</summary>
    private void CancelRunNow()
    {
        ReturnQueuedToInput();
        _host.Controller!.Execute(new CancelRun());
        _state.Text = "Cancelling…";
    }

    /// <summary>Sends or runs what is in the box. Text that is refused (a command during a run, a missing folder) stays in the box.</summary>
    private void Submit()
    {
        string raw = _input.Text.Replace("\r\n", "\n");
        if (raw.Trim().Length == 0)
        {
            return;
        }

        _input.Text = string.Empty;
        ResizeInput();
        _refused = false;
        bool accepted;
        if (raw.StartsWith('/'))
        {
            Command(raw.Trim());
            accepted = !_refused;
        }
        else
        {
            // A leading space sends text that only starts with "/".
            accepted = Send(raw.StartsWith(" /") ? raw[1..] : raw.Trim());
        }
        if (accepted)
        {
            Remember(raw.Trim());
        }
        else
        {
            _input.Text = raw;
            _input.CaretOffset = raw.Length;
        }
    }

    /// <summary>Starts a turn, or during a run queues the message for the next step. False when it was refused.</summary>
    private bool Send(string text, bool fromInputBox = true, IReadOnlyList<ToolImage>? attached = null)
    {
        if (_host.Session is not { } session)
        {
            return false;
        }

        if (_host.Running)
        {
            session.QueueMessage(text, [.. CollectImages(text, session, fromInputBox), .. attached ?? []]);
            _builder.User(text, queued: true);
            _transcript.Changed();
            return true;
        }
        if (session.FolderMissing)
        {
            OfferMove(session);
            return false;
        }
        IReadOnlyList<ToolImage> images = [.. CollectImages(text, session, fromInputBox), .. attached ?? []];
        _builder.User(text);
        _transcript.Changed();
        SetWorking(true, "Working…");
        _host.Controller!.Execute(new SendMessage(text, images));
        Watch(_host.Controller.CurrentRun!);
        return true;
    }

    /// <summary>
    /// Clears the working state when a run ends without its own done event (a fault), and disarms Esc so
    /// a warning never carries into the next run.
    /// </summary>
    private void Watch(Task<RunResult> run)
    {
        _ = run.ContinueWith(
            finished => _app.Invoke(() =>
            {
                _escArmedUntil = DateTime.MinValue;
                if (finished.IsFaulted)
                {
                    SetWorking(false, "Failed");
                    Notice($"The run failed: {finished.Exception!.GetBaseException().Message}", error: true);
                }
                ContinueQueued(finished);
                UpdateInfo();
            }),
            TaskScheduler.Default);
    }
}
