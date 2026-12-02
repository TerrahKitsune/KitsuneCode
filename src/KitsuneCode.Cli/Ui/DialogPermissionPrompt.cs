using KitsuneCode.Core.Tools;
using Terminal.Gui.App;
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
                int? repeat = Dialogs.Choose(app, "Repeated call", $"The model has made the same {request.Tool} call {times} times and was told to stop.\n\n{input}", "Allow", "Refuse");
                answer.TrySetResult(repeat == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            if (request.Remembers is not { } r)
            {
                int? once = Dialogs.Choose(app, "Permission", $"The agent wants to run {request.Reason}.\n\n{input}", "Allow once", "Deny");
                answer.TrySetResult(once == 0 ? PermissionAnswer.AllowOnce : PermissionAnswer.Deny);
                return;
            }
            int? choice = Dialogs.Choose(app, "Permission", $"The agent wants to run {request.Reason}.\n\n{input}\n\n\"Always allow\" remembers {r} for this session.", "Allow once", "Always allow", "Deny");
            answer.TrySetResult(choice switch { 0 => PermissionAnswer.AllowOnce, 1 => PermissionAnswer.AlwaysAllow, _ => PermissionAnswer.Deny });
        });
        return answer.Task;
    }
}
