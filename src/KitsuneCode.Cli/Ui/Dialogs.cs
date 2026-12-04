using System.Collections.ObjectModel;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace KitsuneCode.Cli.Ui;

/// <summary>Modal dialogs on the UI thread: pick from a list (with action keys), type a line, confirm.</summary>
internal static class Dialogs
{
    /// <summary>The rows of a <see cref="Dialog"/> that its border, buttons and their shadow take; measured in a real layout (a test checks it).</summary>
    internal const int ChromeRows = 6;

    // ---- running a dialog

    /// <summary>The modal dialogs that are open, innermost last, with their text fields. Only the UI thread touches it.</summary>
    internal static readonly List<(View? Dialog, IReadOnlyList<TextField> Fields)> OpenDialogs = [];

    /// <summary>Whether a modal dialog is open. Read from the control pipe's thread, which only needs to know that the UI thread is busy in a dialog's own loop.</summary>
    internal static bool IsOpen => OpenDialogs.Count > 0;

    /// <summary>
    /// Runs a modal dialog. The first of <paramref name="fields"/> gets the focus once the dialog is running (focus set before then ends on the
    /// default button), and pasted text goes to the focused field.
    /// </summary>
    /// <summary>The screen in cells, for a dialog that wraps its own text; a screen that has not been sized yet reports none, and 80 x 25 stands in.</summary>
    public static System.Drawing.Size ScreenSize(IApplication app) =>
        app.Screen is { Width: > 0, Height: > 0 } sized ? sized.Size : new System.Drawing.Size(80, 25);

    public static void Run(IApplication app, Dialog dialog, params TextField[] fields) => Run(app, dialog, fields.FirstOrDefault(), fields);

    /// <summary>Runs a modal dialog whose focus starts on <paramref name="focus"/>; pasted text still goes to its <paramref name="fields"/>.</summary>
    public static void Run(IApplication app, Dialog dialog, View? focus, IReadOnlyList<TextField> fields)
    {
        var entry = (Dialog: (View?)dialog, Fields: fields);
        OpenDialogs.Add(entry);
        if (focus is not null)
        {
            int tries = 0;
            app.AddTimeout(TimeSpan.FromMilliseconds(10), () =>
            {
                if (focus.HasFocus || ++tries > 50)
                {
                    return false;
                }

                focus.SetFocus();
                return !focus.HasFocus;
            });
        }
        try
        {
            app.Run(dialog);
        }
        finally
        {
            OpenDialogs.Remove(entry);
        }
    }

    /// <summary>
    /// Adds a page's wrapped text at the top of <paramref name="dialog"/>, in <paramref name="rows"/> rows. Text that fits is a label; text with more
    /// lines scrolls with Page Up and Page Down (and the mouse wheel), so the controls below it stay in view. <paramref name="controls"/> are the
    /// views that would otherwise take those keys themselves.
    /// </summary>
    public static void AddPageText(Dialog dialog, IReadOnlyList<string> lines, int rows, params View?[] controls)
    {
        string joined = string.Join('\n', lines);
        if (lines.Count <= rows)
        {
            dialog.Add(new Label { Text = joined, X = 0, Y = 0, Width = Dim.Fill(), Height = lines.Count, HotKeySpecifier = NoHotKey.Specifier });
            return;
        }

        var text = new TextView
        {
            Text = joined,
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = rows,
            ReadOnly = true,
            CanFocus = false,
        };
        dialog.Add(text);

        void Scroll(object? sender, Key key)
        {
            if (key != Key.PageUp && key != Key.PageDown)
            {
                return;
            }

            int by = key == Key.PageUp ? -rows : rows;
            int top = Math.Clamp(text.Viewport.Y + by, 0, lines.Count - rows);
            text.ScrollTo(new System.Drawing.Point(0, top));
            key.Handled = true;
        }

        dialog.KeyDown += Scroll;
        foreach (var control in controls)
        {
            if (control is not null)
            {
                control.KeyDown += Scroll;
            }
        }
    }

    /// <summary>
    /// A paste while a dialog is open: its focused text field takes the text (on one line), or its first field when none has the focus; a
    /// dialog without a field swallows it. False when no dialog is open, so the chat input may take it.
    /// </summary>
    public static bool HandlePaste(string? text)
    {
        if (OpenDialogs.Count == 0)
        {
            return false;
        }

        var fields = OpenDialogs[^1].Fields;
        if (string.IsNullOrEmpty(text) || fields.Count == 0)
        {
            return true;
        }

        var field = fields.FirstOrDefault(f => f.HasFocus) ?? fields[0];
        string line = text.ReplaceLineEndings(" ").Trim('\r', '\n');
        int at = Math.Clamp(field.InsertionPoint, 0, field.Text.Length);
        field.Text = field.Text.Insert(at, line);
        field.InsertionPoint = at + line.Length;
        return true;
    }

    /// <summary>A list to pick from: Enter answers <c>open</c>, an action key its action, each with the selected row; null when cancelled.</summary>
    /// <param name="app">The application the dialog runs in.</param>
    /// <param name="title">The dialog's title.</param>
    /// <param name="help">The line above the list.</param>
    /// <param name="items">The rows.</param>
    /// <param name="actionKeys">The keys that answer an action of their own, with that action.</param>
    /// <param name="selected">The row selected at the start.</param>
    /// <param name="colors">A colour for each row, drawn as its text (the selected row inverted); a null row, or no list, is drawn plain.</param>
    public static (string Action, int Index)? Pick(
        IApplication app,
        string title,
        string help,
        IReadOnlyList<string> items,
        IReadOnlyDictionary<char, string>? actionKeys = null,
        int selected = 0,
        IReadOnlyList<Color?>? colors = null)
    {
        if (items.Count == 0)
        {
            return null;
        }

        (string, int)? result = null;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(85), Height = Dim.Percent(70) };
        var label = new Label { Text = help, X = 0, Y = 0, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier };
        var list = new PickList { X = 0, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(1) };
        if (colors is not null)
        {
            list.RowRender += (_, e) =>
            {
                if (e.Row >= colors.Count || colors[e.Row] is not { } color)
                {
                    return;
                }

                var background = list.GetAttributeForRole(VisualRole.Normal).Background;
                e.RowAttribute = e.Row == list.SelectedItem ? new Attribute(background, color) : new Attribute(color, background);
            };
        }

        list.SetSource(new ObservableCollection<string>(items));
        list.SelectedItem = Math.Clamp(selected, 0, items.Count - 1);
        list.Intercept = key =>
        {
            int index = list.SelectedItem ?? -1;
            if (index < 0)
            {
                return false;
            }

            if (key == Key.Enter)
            {
                result = ("open", index);
            }
            else if (ActionFor(key, actionKeys) is { } action)
            {
                result = (action, index);
            }
            else
            {
                return false;
            }

            dialog.RequestStop();
            return true;
        };
        dialog.Add(label, list);
        list.SetFocus();
        Run(app, dialog);
        return result;
    }

    /// <summary>One line of text; null when cancelled. A secret is shown as asterisks.</summary>
    public static string? Ask(IApplication app, string title, string prompt, string initial = "", bool secret = false)
    {
        string? result = null;

        // A dialog's buttons, shadow and border take ChromeRows of its height; what is left is where the controls go (at Height 7 only one row was).
        int lines = Math.Max(1, (int)Math.Ceiling(prompt.Length / 50.0));
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(70), Height = lines + 2 + ChromeRows };
        var label = new Label { Text = prompt, X = 0, Y = 0, Width = Dim.Fill(), Height = lines, HotKeySpecifier = NoHotKey.Specifier };
        var field = new TextField { Text = initial, X = 1, Y = lines, Width = Dim.Fill(1), Secret = secret };
        field.KeyDown += (_, key) =>
        {
            if (key != Key.Enter)
            {
                return;
            }

            result = field.Text;
            key.Handled = true;
            dialog.RequestStop();
        };
        var ok = new Button { Text = "OK", IsDefault = true };
        ok.Accepting += (_, e) =>
        {
            result = field.Text;
            e.Handled = true;
            dialog.RequestStop();
        };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) =>
        {
            e.Handled = true;
            dialog.RequestStop();
        };
        dialog.Add(label, field);
        Bracket(dialog, field);
        dialog.AddButton(ok);
        dialog.AddButton(cancel);

        Run(app, dialog, field);
        return result;
    }

    /// <summary>
    /// While a dialog is open, closes it once <paramref name="cancellationToken"/> is cancelled. It polls on a UI-thread timer: a
    /// dialog runs its own loop, and a call from another thread would not be served until the dialog returned.
    /// </summary>
    public static IDisposable CloseWhenCancelled(IApplication app, CancellationToken cancellationToken, Func<Dialog?> find)
    {
        bool finished = false;
        app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
        {
            if (finished)
            {
                return false;
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            find()?.RequestStop();
            return false;
        });
        return new Finish(() => finished = true);
    }

    /// <summary>
    /// Runs <paramref name="work"/> off the UI thread while a small dialog says <paramref name="message"/>; Esc or Cancel closes it and cancels
    /// the work. Returns whether it finished, and its result. The UI thread never waits on the task: a UI-thread timer polls it, as the
    /// children line does (blocking on a task whose continuation is posted back to the UI thread is a deadlock).
    /// </summary>
    /// <typeparam name="T">The work's result.</typeparam>
    public static (bool Finished, T? Value) Wait<T>(IApplication app, string title, string message, Func<CancellationToken, Task<T>> work)
    {
        using var cancel = new CancellationTokenSource();
        var task = Task.Run(() => work(cancel.Token), CancellationToken.None);
        bool closed = false;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(50), Height = 2 + ChromeRows };
        dialog.Add(new Label { Text = message, X = 0, Y = 0, Width = Dim.Fill(), Height = 1, HotKeySpecifier = NoHotKey.Specifier });
        var stop = new Button { Text = "Cancel (Esc)" };
        stop.Accepting += (_, e) =>
        {
            e.Handled = true;
            dialog.RequestStop();
        };
        dialog.AddButton(stop);
        app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
        {
            if (closed)
            {
                return false;
            }

            if (!task.IsCompleted)
            {
                return true;
            }

            dialog.RequestStop();
            return false;
        });
        Run(app, dialog);
        closed = true;
        if (!task.IsCompleted)
        {
            cancel.Cancel();
            return (false, default);
        }

        // The task is complete, so reading it doesn't wait; a failed one counts as not finished.
        return task.IsCompletedSuccessfully ? (true, task.Result) : (false, default);
    }

    /// <summary>A question with buttons; the index of the button chosen, or null for Esc.</summary>
    public static int? Choose(IApplication app, string title, string message, params string[] buttons) =>
        QueryBox(app, title, message, buttons);

    public static bool Confirm(IApplication app, string title, string message, string yes) =>
        Choose(app, title, message, yes, "Cancel") == 0;

    /// <summary>The action a key stands for, in either case; null for other keys and for Ctrl or Alt combinations.</summary>
    internal static string? ActionFor(Key key, IReadOnlyDictionary<char, string>? actionKeys) =>
        actionKeys is not null && !key.IsCtrl && !key.IsAlt && key.AsRune.Value is var rune and < 128 && actionKeys.TryGetValue(char.ToLowerInvariant((char)rune), out var action) ? action : null;

    /// <summary>Brackets around a text field, so an empty one still looks like a field to type in.</summary>
    internal static void Bracket(View dialog, TextField field)
    {
        dialog.Add(new Label { Text = "[", X = Pos.Left(field) - 1, Y = Pos.Top(field), HotKeySpecifier = NoHotKey.Specifier });
        dialog.Add(new Label { Text = "]", X = Pos.Right(field), Y = Pos.Top(field), HotKeySpecifier = NoHotKey.Specifier });
    }

    private static int? QueryBox(IApplication app, string title, string message, string[] buttons)
    {
        var entry = (Dialog: (View?)null, Fields: (IReadOnlyList<TextField>)[]);
        OpenDialogs.Add(entry);
        try
        {
            return MessageBox.Query(app, title, message, buttons);
        }
        finally
        {
            OpenDialogs.Remove(entry);
        }
    }

    /// <summary>
    /// A list that offers each key to <see cref="Intercept"/> first: <see cref="ListView"/> otherwise takes letters for
    /// its jump-to-item search and a letter action key never arrives.
    /// </summary>
    internal sealed class PickList : ListView
    {
        public Func<Key, bool>? Intercept { get; set; }

        protected override bool OnKeyDown(Key key) => Intercept?.Invoke(key) == true || base.OnKeyDown(key);
    }

    private sealed class Finish(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
