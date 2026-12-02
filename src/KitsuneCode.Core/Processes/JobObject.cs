using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KitsuneCode.Core.Processes;

/// <summary>
/// A Windows job object that kills every process in it when it is closed or terminated. Children inherit the job
/// of the process that starts them, MSYS forks included, so membership is a reliable "everything this started".
/// On Linux the same API tracks process ids and kills their trees (<see cref="LinuxProcesses"/>); no Windows call is
/// made there.
/// </summary>
public sealed partial class JobObject : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    private static JobObject? _session;

    /// <summary>Null off Windows.</summary>
    private readonly SafeJobHandle? _handle;
    private readonly List<int> _tracked = [];

    private JobObject(SafeJobHandle? handle) => _handle = handle;

    /// <summary>On Linux, a front end that ends cleanly on SIGTERM and SIGHUP sets this; it returns true when it took the signal. Not used on Windows.</summary>
    public static Func<bool>? GracefulStop { get => LinuxProcesses.GracefulStop; set => LinuxProcesses.GracefulStop = value; }

    /// <summary>
    /// Puts this process in a kill-on-close job, once. The handle stays open for the life of the process, so
    /// exiting, crashing or being killed ends every child.
    /// </summary>
    public static void EnterSessionJob()
    {
        if (_session is not null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            LinuxProcesses.Install();
            _session = new JobObject(null);
            return;
        }
        var job = CreateKillOnClose();
        if (!AssignProcessToJobObject(job._handle!, Process.GetCurrentProcess().Handle))
        {
            throw new InvalidOperationException($"Could not put KitsuneCode in its job object (error {Marshal.GetLastPInvokeError()}).");
        }

        _session = job;
    }

    /// <summary>Adds a process (and through inheritance everything it starts afterwards) to this job.</summary>
    public bool TryAdd(Process process)
    {
        if (_handle is null)
        {
            lock (_tracked)
            {
                _tracked.Add(process.Id);
            }

            return true;
        }
        try
        {
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch (InvalidOperationException)
        {
            return false;
        } // the process already exited
    }

    /// <summary>Kills every process in the job now.</summary>
    public void Terminate()
    {
        if (_handle is null)
        {
            int[] roots;
            lock (_tracked)
            {
                roots = [.. _tracked];
            }

            foreach (int pid in roots)
            {
                LinuxProcesses.KillTree(pid);
            }

            return;
        }
        TerminateJobObject(_handle, 1);
    }

    public void Dispose() => _handle?.Dispose();

    /// <summary>A job to group processes for <see cref="Terminate"/>; closing it leaves them running unless <paramref name="killOnClose"/>.</summary>
    internal static JobObject Create(bool killOnClose)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new JobObject(null);
        }

        var handle = CreateJobObjectW(nint.Zero, null);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException($"CreateJobObject failed (error {Marshal.GetLastPInvokeError()}).");
        }

        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = killOnClose ? KillOnJobClose : 0 } };
        if (!SetInformationJobObject(handle, ExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<ExtendedLimit>()))
        {
            throw new InvalidOperationException($"SetInformationJobObject failed (error {Marshal.GetLastPInvokeError()}).");
        }

        return new JobObject(handle);
    }

    private static JobObject CreateKillOnClose() => Create(killOnClose: true);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
public ulong ReadOps;
public ulong WriteOps;
public ulong OtherOps;
public ulong ReadBytes;
public ulong WriteBytes;
public ulong OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private sealed class SafeJobHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }
}
