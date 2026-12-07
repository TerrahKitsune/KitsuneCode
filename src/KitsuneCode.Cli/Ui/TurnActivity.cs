using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Cli.Ui;

/// <summary>What a running turn is doing right now, in a word or two for the state line, followed from its events.</summary>
internal sealed class TurnActivity
{
    /// <summary>Between the things that can be named: the request is out and nothing has come back yet.</summary>
    public const string Waiting = "Working…";

    private readonly Dictionary<string, string> _runningTools = [];

    public string Text { get; private set; } = Waiting;

    public void Reset()
    {
        _runningTools.Clear();
        Text = Waiting;
    }

    /// <summary>Takes one event of the turn. True when <see cref="Text"/> changed.</summary>
    public bool Apply(SessionEvent e)
    {
        string? text = e switch
        {
            ReasoningDelta => "Thinking…",
            TextDelta => "Writing…",
            ToolStarted started => Tools(() => _runningTools[started.CallId] = started.Tool),
            ToolFinished finished => Tools(() => _runningTools.Remove(finished.CallId)),
            RunError { Retryable: true } retry => string.Join(' ', retry.Message.Split(' ').Take(2)),
            ReviewStarted => "Reviewing…",
            UserMessage { Source: ReviewMessage.Source } => Waiting,
            _ => null,
        };
        if (text is null || text == Text)
        {
            return false;
        }

        Text = text;
        return true;
    }

    private string Tools(Action change)
    {
        change();
        return _runningTools.Count switch
        {
            0 => Waiting,
            1 => $"Running {_runningTools.Values.Single()}…",
            _ => $"Running {_runningTools.Count} tools…",
        };
    }
}
