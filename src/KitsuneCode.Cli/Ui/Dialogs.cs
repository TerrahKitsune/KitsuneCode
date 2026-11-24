using System.Collections.ObjectModel;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>Modal dialogs on the UI thread: pick from a list (with action keys), type a line, confirm.</summary>
static class Dialogs
{
    /// <summary>The action a key stands for, in either case; null for other keys and for Ctrl or Alt combinations.</summary>
    internal static string? ActionFor(Key key, IReadOnlyDictionary<char, string>? actionKeys) =>
        actionKeys is not null && !key.IsCtrl && !key.IsAlt && key.AsRune.Value is var rune and < 128
        && actionKeys.TryGetValue(char.ToLowerInvariant((char)rune), out var action) ? action : null;

    public static (string Action, int Index)? Pick(IApplication app, string title, string help, IReadOnlyList<string> items,
        IReadOnlyDictionary<char, string>? actionKeys = null, int selected = 0)
    {
        if (items.Count == 0) return null;
        (string, int)? result = null;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(85), Height = Dim.Percent(70) };
        var label = new Label { Text = help, X = 0, Y = 0, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier };
        var list = new PickList { X = 0, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(1) };
        list.SetSource(new ObservableCollection<string>(items));
        list.SelectedItem = Math.Clamp(selected, 0, items.Count - 1);
        list.Intercept = key =>
        {
            int index = list.SelectedItem ?? -1;
            if (index < 0) return false;
            if (key == Key.Enter) result = ("open", index);
            else if (ActionFor(key, actionKeys) is { } action)
                result = (action, index);
            else return false;
            dialog.RequestStop();
            return true;
        };
        dialog.Add(label, list);
        list.SetFocus();
        app.Run(dialog);
        return result;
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

    /// <summary>One line of text; null when cancelled. A secret is shown as asterisks.</summary>
    public static string? Ask(IApplication app, string title, string prompt, string initial = "", bool secret = false)
    {
        string? result = null;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(70), Height = 7 };
        var label = new Label { Text = prompt, X = 0, Y = 0, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier };
        var field = new TextField { Text = initial, X = 0, Y = 1, Width = Dim.Fill(), Secret = secret };
        field.KeyDown += (_, key) =>
        {
            if (key != Key.Enter) return;
            result = field.Text;
            key.Handled = true;
            dialog.RequestStop();
        };
        var ok = new Button { Text = "OK", IsDefault = true };
        ok.Accepting += (_, e) => { result = field.Text; e.Handled = true; dialog.RequestStop(); };
        var cancel = new Button { Text = "Cancel" };
        cancel.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.Add(label, field);
        dialog.AddButton(ok);
        dialog.AddButton(cancel);
        field.SetFocus();
        app.Run(dialog);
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
            if (finished) return false;
            if (!cancellationToken.IsCancellationRequested) return true;
            find()?.RequestStop();
            return false;
        });
        return new Finish(() => finished = true);
    }

    sealed class Finish(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>
    /// Runs <paramref name="work"/> off the UI thread while a small dialog says <paramref name="message"/>; Esc or Cancel closes it and cancels
    /// the work. Returns whether it finished, and its result. The UI thread never waits on the task: a UI-thread timer polls it, as the
    /// children line does (blocking on a task whose continuation is posted back to the UI thread is a deadlock).
    /// </summary>
    public static (bool Finished, T? Value) Wait<T>(IApplication app, string title, string message, Func<CancellationToken, Task<T>> work)
    {
        using var cancel = new CancellationTokenSource();
        var task = Task.Run(() => work(cancel.Token), CancellationToken.None);
        bool closed = false;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(50), Height = 6 };
        dialog.Add(new Label { Text = message, X = 0, Y = 0, Width = Dim.Fill(), HotKeySpecifier = NoHotKey.Specifier });
        var stop = new Button { Text = "Cancel (Esc)" };
        stop.Accepting += (_, e) => { e.Handled = true; dialog.RequestStop(); };
        dialog.AddButton(stop);
        app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
        {
            if (closed) return false;
            if (!task.IsCompleted) return true;
            dialog.RequestStop();
            return false;
        });
        app.Run(dialog);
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
        MessageBox.Query(app, title, message, buttons);

    public static bool Confirm(IApplication app, string title, string message, string yes) =>
        Choose(app, title, message, yes, "Cancel") == 0;
}
