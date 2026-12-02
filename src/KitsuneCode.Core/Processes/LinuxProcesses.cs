using System.Runtime.InteropServices;

namespace KitsuneCode.Core.Processes;

/// <summary>
/// Linux has no job objects, so a process's tree is found by following parent pids through <c>/proc</c>. A process
/// that started a session of its own (<c>setsid</c>) is no longer in the tree: it survives, as detaching is meant
/// to. <c>kc</c> is a child subreaper, so orphans of its children are still found. <c>kill -9</c> of <c>kc</c> can't
/// be cleaned up.
/// </summary>
internal static partial class LinuxProcesses
{
    private const int SetChildSubreaper = 36;

    private static readonly List<PosixSignalRegistration> Registrations = [];

    /// <summary>Set by a front end that ends cleanly on SIGTERM and SIGHUP (<c>kc run --cli-interactive</c>): it returns true when it took the signal, and the process then exits by itself.</summary>
    public static Func<bool>? GracefulStop { get; set; }

    /// <summary>
    /// The pids below <paramref name="pid"/>, children first as found; <paramref name="pid"/> itself is not included.
    /// A child that started a session of its own is left out with everything below it, even while its parent is
    /// still alive.
    /// </summary>
    public static IReadOnlyList<int> Descendants(int pid)
    {
        var processes = new Dictionary<int, (int Parent, int Session)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(dir), out int child) && Stat(child) is { } stat)
            {
                processes[child] = stat;
            }
        }

        if (!processes.TryGetValue(pid, out var root))
        {
            return [];
        }

        var children = processes.Where(p => p.Value.Session == root.Session).ToLookup(p => p.Value.Parent, p => p.Key);
        var found = new List<int>();
        var pending = new Queue<int>([pid]);
        while (pending.Count > 0)
        {
            foreach (int child in children[pending.Dequeue()])
            {
                found.Add(child);
                pending.Enqueue(child);
            }
        }

        return found;
    }

    /// <summary>Kills <paramref name="pid"/> and everything below it.</summary>
    public static void KillTree(int pid)
    {
        // A second pass catches what the first pass's victims forked in between.
        for (int pass = 0; pass < 2; pass++)
        {
            var targets = Descendants(pid).Reverse().ToList();
            if (pass == 0)
            {
                targets.Add(pid);
            }

            foreach (int target in targets)
            {
                Kill(target);
            }
        }
    }

    /// <summary>Kills everything this process started that is still its descendant.</summary>
    public static void KillDescendants()
    {
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (int target in Descendants(Environment.ProcessId).Reverse())
            {
                Kill(target);
            }
        }
    }

    /// <summary>
    /// Ends the children on exit, SIGTERM and SIGHUP (what an SSH disconnect sends); the signals then end the process
    /// with the conventional 128 + signal status.
    /// </summary>
    public static void Install()
    {
        // Orphans (a background job whose shell exited, a grandchild of an MCP server that quit) then come to kc instead
        // of init, so they are still found. Those in another session (setsid) stay out of the walk.
        _ = prctl(SetChildSubreaper, 1, 0, 0, 0);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillDescendants();
        foreach (var (signal, status) in new[] { (PosixSignal.SIGTERM, 143), (PosixSignal.SIGHUP, 129) })
            Registrations.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                if (GracefulStop?.Invoke() == true)
                {
                    return;
                }

                KillDescendants();
                Environment.Exit(status);
            }));
    }

    /// <summary>The parent and session ids from <c>/proc/&lt;pid&gt;/stat</c> (<c>pid (name) state ppid pgrp session …</c>; the name can hold spaces and brackets).</summary>
    private static (int Parent, int Session)? Stat(int pid)
    {
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 3 && int.TryParse(fields[1], out int parent) && int.TryParse(fields[3], out int session) ? (parent, session) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Kill(int pid) => _ = kill(pid, 9);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static partial int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
