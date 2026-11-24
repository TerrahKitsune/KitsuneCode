using Terminal.Gui.Views;
using KitsuneCode.Core.Control;

namespace KitsuneCode.Cli.Ui;

/// <summary>One compact line under the status bar while the session has children: <c>children: ses_01a20d54 build running · ses_01a20d71 plan waiting</c>.</summary>
sealed partial class ChatWindow
{
    readonly Label _children = new() { Visible = false };
    int _childrenRow;
    bool _childrenTimer;
    bool _childrenPolling;

    public string? ChildrenLine => _children.Visible ? _children.Text : null;

    /// <summary>The line for these children, or null when there are none. State is running, idle, waiting (for input) or ended.</summary>
    internal static string? FormatChildren(IEnumerable<(string Id, string? Agent, string State)> children)
    {
        var parts = children.Select(c => $"{ShortId(c.Id)} {c.Agent ?? "?"} {c.State}").ToList();
        return parts.Count == 0 ? null : "children: " + string.Join(" · ", parts);
    }

    static string ShortId(string id) => id.Length <= 12 ? id : id[..12];

    static string ChildState(SessionStatus status) =>
        !status.Live ? "ended"
        : status.State.StartsWith("waiting", StringComparison.Ordinal) ? "waiting"
        : status.State == SessionStatus.Ending ? "ending"
        : status.State;

    void StartChildrenLine()
    {
        if (_childrenTimer) return;
        _childrenTimer = true;
        _app.AddTimeout(TimeSpan.FromSeconds(2), () =>
        {
            RefreshChildren();
            return true;
        });
    }

    /// <summary>Reads the children's states off the UI thread (each is a call over a pipe) and shows the line.</summary>
    void RefreshChildren()
    {
        if (_childrenPolling) return;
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
                    catch (Core.Agent.SessionException) { rows.Add((info.Id, info.LastAgent, "ended")); }
                }
                string? text = FormatChildren(rows);
                _app.Invoke(() => ShowChildren(text));
            }
            finally { _childrenPolling = false; }
        });
    }

    void ShowChildren(string? text)
    {
        if (text is not null) _children.Text = text;
        _children.Visible = text is not null;
        int row = text is null ? 0 : 1;
        if (row == _childrenRow) return;
        _childrenRow = row;
        ResizeInput();
    }
}
