using KitsuneCode.Core.Agent;

namespace KitsuneCode.Cli.Ui;

/// <content>The open session's schedule: a timer fires each entry that comes due while the window is idle.</content>
internal sealed partial class ChatWindow
{
    private static readonly TimeSpan ScheduleTick = TimeSpan.FromSeconds(1);

    private void StartScheduleTimer()
    {
        _app.AddTimeout(ScheduleTick, () =>
        {
            FireDue();
            return true;
        });
    }

    /// <summary>Starts the turn of an entry that has come due, as a sent message does, while no run goes on, nothing is asked and no message waits.</summary>
    private void FireDue()
    {
        if (_host.Session is not { } session || _host.Running || Dialogs.IsOpen || session.HasQueued || session.FolderMissing)
        {
            return;
        }

        if (session.TakeDue() is not { } entry)
        {
            return;
        }

        SetWorking(true, "Working…");
        _host.Controller!.Execute(new RunScheduled(entry));
        Watch(_host.Controller.CurrentRun!);
    }
}
