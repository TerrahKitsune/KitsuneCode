using System.Diagnostics.CodeAnalysis;
using KitsuneCode.Core.Control;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>One compact line under the status bar while the session has children: <c>children: ses_01a20d54 build running · ses_01a20d71 plan waiting</c>.</summary>
internal sealed partial class ChatWindow
{
    private const string Ended = "ended";

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = DisposedAsSubview)]
    private readonly Label _children = new() { Visible = false, HotKeySpecifier = NoHotKey.Specifier };

    private int _childrenRow;
    private bool _childrenTimer;
    private bool _childrenPolling;

    public string? ChildrenLine => _children.Visible ? _children.Text : null;

    /// <summary>The rows of the status bar's state, agent name and model text, and of the children line. For tests.</summary>
    public (int State, int Agent, int Info, int Children) StatusRows => (_state.Frame.Y, _agentName.Frame.Y, _info.Frame.Y, _children.Frame.Y);

    /// <summary>
    /// The line for these children, or null when there are none: each live one (running, idle, waiting for input) by id, agent
    /// and state, then how many have ended.
    /// </summary>
    internal static string? FormatChildren(IEnumerable<(string Id, string? Agent, string State)> children)
    {
        var all = children.ToList();
        if (all.Count == 0)
        {
            return null;
        }

        var parts = all.Where(c => c.State != Ended).Select(c => $"{ShortId(c.Id)} {c.Agent ?? "?"} {c.State}").ToList();
        int ended = all.Count - parts.Count;
        if (ended > 0)
        {
            parts.Add($"{ended} ended");
        }

        return "children: " + string.Join(" · ", parts);
    }

    private static string ShortId(string id) => id.Length <= 12 ? id : id[..12];

    private static string ChildState(SessionStatus status) =>
        !status.Live ? Ended : status.State.StartsWith("waiting", StringComparison.Ordinal) ? "waiting" : status.State == SessionStatus.Ending ? "ending" : status.State;

    private void StartChildrenLine()
    {
        if (_childrenTimer)
        {
            return;
        }

        _childrenTimer = true;
        _app.AddTimeout(TimeSpan.FromSeconds(2), () =>
        {
            RefreshChildren();
            return true;
        });
    }

    /// <summary>Reads the children's states off the UI thread (each is a call over a pipe) and shows the line.</summary>
    private void RefreshChildren()
    {
        if (_childrenPolling)
        {
            return;
        }

        if (_host.Session is not { Children: { } kids })
        {
            ShowChildren(null);
            return;
        }
        var list = kids.List();
        if (list.Count == 0)
        {
            ShowChildren(null);
            return;
        }
        _childrenPolling = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var rows = new List<(string, string?, string)>();
                foreach (var info in list)
                {
                    try
                    {
                        var status = await kids.Control.StatusAsync(info.Id, CancellationToken.None);
                        rows.Add((info.Id, status.Agent ?? info.LastAgent, ChildState(status)));
                    }
                    catch (Core.Agent.SessionException)
                    {
                        rows.Add((info.Id, info.LastAgent, Ended));
                    }
                }
                string? text = FormatChildren(rows);
                _app.Invoke(() => ShowChildren(text));
            }
            finally
            {
                _childrenPolling = false;
            }
        });
    }

    private void ShowChildren(string? text)
    {
        if (text is not null)
        {
            _children.Text = text;
        }

        _children.Visible = text is not null;
        int row = text is null ? 0 : 1;
        if (row == _childrenRow)
        {
            return;
        }

        _childrenRow = row;
        ResizeInput();
    }
}
