using System.Diagnostics;

namespace KitsuneCode.Core.Processes;

/// <summary>How a process that a tool or a hook started is waited for and ended, whoever reads its output.</summary>
internal static class ProcessExit
{
    private static readonly TimeSpan DrainAfterExit = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Waits for <paramref name="process"/> to exit. When <paramref name="deadline"/> is cancelled first, the process and everything it started
    /// in <paramref name="job"/> are killed and the answer is false.
    /// </summary>
    public static async Task<bool> WaitAsync(Process process, JobObject job, CancellationToken deadline)
    {
        try
        {
            await process.WaitForExitAsync(deadline);
            return true;
        }
        catch (OperationCanceledException)
        {
            job.Terminate();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            return false;
        }
    }

    /// <summary>A background child can hold the pipes open after the exit: this reads what is there, then stops <paramref name="reading"/>.</summary>
    public static async Task DrainAsync(Task reading, CancellationTokenSource stopReading)
    {
        await Task.WhenAny(reading, Task.Delay(DrainAfterExit, CancellationToken.None));
        stopReading.Cancel();
        try
        {
            await reading;
        }
        catch (OperationCanceledException)
        {
            // Stopped as asked.
        }
    }
}
