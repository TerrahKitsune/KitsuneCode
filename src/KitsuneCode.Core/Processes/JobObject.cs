using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KitsuneCode.Core.Processes;

/// <summary>
/// A Windows job object that kills every process in it when it is closed or terminated. Children inherit the job
/// of the process that starts them, MSYS forks included, so membership is a reliable "everything this started".
/// </summary>
public sealed partial class JobObject : IDisposable
{
    const uint KillOnJobClose = 0x2000;
    const int ExtendedLimitInformation = 9;

    readonly SafeJobHandle _handle;

    JobObject(SafeJobHandle handle) => _handle = handle;

    static JobObject? _session;

    /// <summary>
    /// Puts this process in a kill-on-close job, once. The handle stays open for the life of the process, so
    /// exiting, crashing or being killed ends every child.
    /// </summary>
    public static void EnterSessionJob()
    {
        if (_session is not null || !OperatingSystem.IsWindows()) return;
        var job = CreateKillOnClose();
        if (!AssignProcessToJobObject(job._handle, Process.GetCurrentProcess().Handle))
            throw new InvalidOperationException($"Could not put KitsuneCode in its job object (error {Marshal.GetLastPInvokeError()}).");
        _session = job;
    }

    public static JobObject CreateKillOnClose() => Create(killOnClose: true);

    /// <summary>A job to group processes for <see cref="Terminate"/>; closing it leaves them running unless <paramref name="killOnClose"/>.</summary>
    public static JobObject Create(bool killOnClose)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid) throw new InvalidOperationException($"CreateJobObject failed (error {Marshal.GetLastPInvokeError()}).");
        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = killOnClose ? KillOnJobClose : 0 } };
        if (!SetInformationJobObject(handle, ExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<ExtendedLimit>()))
            throw new InvalidOperationException($"SetInformationJobObject failed (error {Marshal.GetLastPInvokeError()}).");
        return new JobObject(handle);
    }

    /// <summary>Adds a process (and through inheritance everything it starts afterwards) to this job.</summary>
    public bool TryAdd(Process process)
    {
        try { return AssignProcessToJobObject(_handle, process.Handle); }
        catch (InvalidOperationException) { return false; } // the process already exited
    }

    /// <summary>Kills every process in the job now.</summary>
    public void Terminate() => TerminateJobObject(_handle, 1);

    public void Dispose() => _handle.Dispose();

    sealed class SafeJobHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeJobHandle CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeJobHandle job, int infoClass, ref ExtendedLimit info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
