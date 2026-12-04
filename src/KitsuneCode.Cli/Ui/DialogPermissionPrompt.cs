using KitsuneCode.Core.Tools;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace KitsuneCode.Cli.Ui;

/// <summary>Asks the user about an <c>ask</c> tool call: Allow once, Always allow (this session), Deny.</summary>
internal sealed class DialogPermissionPrompt(IApplication app) : IPermissionPrompt
{
    public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<PermissionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => answer.TrySetResult(PermissionAnswer.Deny));
        _ = answer.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        app.Invoke(() =>
        {
            if (answer.Task.IsCompleted)
            {
                return;
            }

            string input = PermissionText.Describe(request.Tool, request.Input, Directory.GetCurrentDirectory());
            input = PermissionText.Fit(input);

            // Cancelled by the run, or answered through kc answer: the dialog closes too.
            using var closeOnCancel = Dialogs.CloseWhenCancelled(app, cancellationToken, () => app.TopRunnableView as Dialog);
            if (request.RepeatedCalls is { } times)
            {
                int? repeat = Show(app, "Repeated call", $"The model has made the same {request.Tool} call {times} times and was told to stop.\n\n{input}", "Allow", "Refuse");
                answer.TrySetResult(repeat == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            if (request.Remembers is not { } r)
            {
                int? once = Show(app, "Permission", $"The agent wants to run {request.Reason}.\n\n{input}", "Allow once", "Deny");
                answer.TrySetResult(once == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            int? choice = Show(app, "Permission", $"The agent wants to run {request.Reason}.\n\n\"Always allow\" remembers {r} for this session.\n\n{input}", "Allow once", "Always allow", "Deny");
            answer.TrySetResult(choice switch { 0 => PermissionAnswer.AllowOnce, 1 => PermissionAnswer.AlwaysAllow, _ => PermissionAnswer.Deny });
        });
        return answer.Task;
    }

    /// <summary>
    /// The prompt's text, left-aligned and shown from the top so what the tool is comes first; a text taller than the screen scrolls
    /// (arrow keys, Page Up/Down, the mouse wheel) while the buttons stay in view. The index of the button chosen, or null for Esc.
    /// </summary>
    internal static int? Show(IApplication app, string title, string message, params string[] buttons)
    {
        var screen = Dialogs.ScreenSize(app);
        int width = Math.Max(40, screen.Width * 85 / 100);
        var lines = TranscriptView.Wrap(message, width - 4).ToList();

        using var dialog = new Dialog { Title = title, Width = width, Height = Math.Min(lines.Count + Dialogs.ChromeRows, screen.Height) };
        var text = new TextView
        {
            Text = string.Join('\n', lines),
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            CanFocus = false,
        };
        dialog.Add(text);
        dialog.KeyDown += (_, key) =>
        {
            if (ScrollBy(key, text.Viewport.Height) is { } rows)
            {
                int top = Math.Clamp(text.Viewport.Y + rows, 0, Math.Max(0, lines.Count - text.Viewport.Height));
                text.ScrollTo(new System.Drawing.Point(0, top));
                key.Handled = true;
            }
        };

        int? chosen = null;
        Button? first = null;
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var button = new Button { Text = buttons[i] };
            first ??= button;
            button.Accepting += (_, e) =>
            {
                chosen = index;
                e.Handled = true;
                dialog.RequestStop();
            };
            dialog.AddButton(button);
        }

        Dialogs.Run(app, dialog, first, []);
        return chosen;
    }

    private static int? ScrollBy(Key key, int page)
    {
        if (key == Key.CursorUp)
        {
            return -1;
        }

        if (key == Key.CursorDown)
        {
            return 1;
        }

        if (key == Key.PageUp)
        {
            return -page;
        }

        if (key == Key.PageDown)
        {
            return page;
        }

        return null;
    }
}
