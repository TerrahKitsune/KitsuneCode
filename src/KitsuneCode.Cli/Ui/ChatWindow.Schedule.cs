using KitsuneCode.Core.Agent;

namespace KitsuneCode.Cli.Ui;

/// <content>
/// The open session's schedule: a timer fires each entry that comes due while the window is idle, and meanwhile the status area counts down to the next one
/// and the title line names its time.
/// </content>
internal sealed partial class ChatWindow
{
    private static readonly TimeSpan ScheduleTick = TimeSpan.FromSeconds(1);

    /// <summary>The countdown the status area shows, or null when it shows none.</summary>
    private string? _countdown;

    /// <summary>The status area's countdown to <paramref name="entry"/>: "waiting for the build to finish · 4:12", "loop: check the logs · 2:30".</summary>
    internal static string Countdown(ScheduleEntry entry, TimeSpan left)
    {
        string what = entry.IsWakeUp ? $"waiting for {entry.Label}" : $"loop: {entry.Label}";
        string time = left >= TimeSpan.FromHours(1) ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss");
        return $"{what} · {time}";
    }

    /// <summary>The title line's part for the next scheduled turn ("  next: 15:05"), or nothing.</summary>
    private static string NextInTitle(AgentSession session) =>
        session.NextDue is { } due ? $"  next: {due.ToLocalTime():HH:mm}" : string.Empty;

    private void StartScheduleTimer()
    {
        _app.AddTimeout(ScheduleTick, () =>
        {
            FireDue();
            ShowSchedule();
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

    /// <summary>While idle with something scheduled, the status area counts down instead of the plain idle look; it says "Ready" again once the schedule is empty.</summary>
    private void ShowSchedule()
    {
        if (_host.Session is not { } session)
        {
            return;
        }

        ShowFolder();
        if (_spinner.Visible || _note is not null)
        {
            return;
        }

        string? countdown = session.NextScheduled() is { } next ? Countdown(next.Entry, next.Left) : null;
        if (countdown is not null)
        {
            _state.Text = countdown;
        }
        else if (_countdown is not null && _state.Text == _countdown)
        {
            _state.Text = "Ready";
        }

        _countdown = countdown;
    }
}
