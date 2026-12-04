namespace KitsuneCode.Cli.Ui;

/// <content>Input history (Up and Down at the first and last line) and messages sent during a run.</content>
internal sealed partial class ChatWindow
{
    private const int HistoryLimit = 200;

    /// <summary>Everything entered since kc started, slash commands included, oldest first.</summary>
    private readonly List<string> _entered = [];
    private List<string> _history = [];
    private int _historyAt = -1;
    private string _draft = string.Empty;

    private void Remember(string text)
    {
        _entered.Add(text);
        _historyAt = -1;
    }

    /// <summary>Newest first: this run's entries, then the user messages stored for the working folder; each text once.</summary>
    private List<string> BuildHistory()
    {
        var stored = _host.Session is { } session ? _host.Store.UserPrompts(session.WorkingFolder, HistoryLimit) : [];
        return [.. Enumerable.Reverse(_entered).Concat(stored).Distinct().Take(HistoryLimit)];
    }

    /// <summary>True when the caret is on the first line (and its first wrapped row).</summary>
    private bool CaretOnFirstLine()
    {
        string text = _input.Text;
        int caret = Math.Min(_input.CaretOffset, text.Length);
        return !text.AsSpan(0, caret).Contains('\n') && caret < Math.Max(1, _input.Viewport.Width);
    }

    /// <summary>True when the caret is on the last line (and its last wrapped row).</summary>
    private bool CaretOnLastLine()
    {
        string text = _input.Text;
        int caret = Math.Min(_input.CaretOffset, text.Length);
        int lastBreak = text.LastIndexOf('\n');
        if (lastBreak >= caret)
        {
            return false;
        }

        return text.Length - caret < Math.Max(1, _input.Viewport.Width);
    }

    private bool HistoryUp()
    {
        if (!CaretOnFirstLine())
        {
            return false;
        }

        if (_historyAt < 0)
        {
            if (_input.Text.Length == 0 && PullBackQueued())
            {
                return true;
            }

            _history = BuildHistory();
            if (_history.Count == 0)
            {
                return false;
            }

            _draft = _input.Text;
            _historyAt = 0;
        }
        else if (_historyAt + 1 < _history.Count)
        {
            _historyAt++;
        }
        else
        {
            return true;
        }

        ShowFromHistory(_history[_historyAt]);
        return true;
    }

    private bool HistoryDown()
    {
        if (_historyAt < 0 || !CaretOnLastLine())
        {
            return false;
        }

        _historyAt--;
        ShowFromHistory(_historyAt < 0 ? _draft : _history[_historyAt]);
        return true;
    }

    private void ShowFromHistory(string text)
    {
        _input.Text = text;
        _input.CaretOffset = text.Length;
    }

    /// <summary>Typing over a history entry makes it the new draft, so Down no longer steps through history.</summary>
    private void HistoryEdited()
    {
        if (_historyAt >= 0 && _input.Text != _history[_historyAt])
        {
            _historyAt = -1;
        }
    }

    // ---- messages sent during a run

    /// <summary>Up in an empty box: the newest queued message comes back for editing and leaves the queue.</summary>
    private bool PullBackQueued()
    {
        if (_host.Session?.UnqueueNewest() is not { } queued)
        {
            return false;
        }

        _builder.RemoveQueued(queued.Text);
        _transcript.Changed();
        ShowFromHistory(RestoreImages(queued));
        _historyAt = -1;
        return true;
    }

    /// <summary>Every queued message goes back into the input box (after what is typed there), oldest first.</summary>
    private void ReturnQueuedToInput()
    {
        if (_host.Session is not { } session)
        {
            return;
        }

        var queued = session.ReturnQueued();
        if (queued.Count == 0)
        {
            return;
        }

        foreach (var message in queued)
        {
            _builder.RemoveQueued(message.Text);
        }

        _transcript.Changed();
        string back = string.Join("\n\n", queued.Select(RestoreImages)); // the images come back with their messages
        ShowFromHistory(_input.Text.Length > 0 ? _input.Text + "\n\n" + back : back);
        _historyAt = -1;
    }

    /// <summary>
    /// After a run: messages still queued go back to the box when the run was cancelled, otherwise they start the next
    /// turn (the rest follow at its first step).
    /// </summary>
    private void ContinueQueued(Task<Core.Agent.RunResult> run)
    {
        if (_host.Session is not { } session || !session.HasQueued || _host.Running)
        {
            return;
        }

        if (run.IsCompletedSuccessfully && run.Result.Finish == "cancelled")
        {
            ReturnQueuedToInput();
            return;
        }
        var next = session.UnqueueOldest()!;
        _builder.MarkSent(next.Text);
        _transcript.Changed();
        SetWorking(true, "Working…");
        _host.Controller!.Execute(new Core.Agent.SendMessage(next.Text, next.Images));
        Watch(_host.Controller.CurrentRun!);
    }
}
