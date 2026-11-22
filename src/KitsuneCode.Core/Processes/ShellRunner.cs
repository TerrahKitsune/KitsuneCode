using System.Diagnostics;
using System.Text;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Processes;

public sealed record ShellResult(string Output, int? ExitCode, bool TimedOut);

/// <summary>
/// Runs one shell command as a fresh process: Git Bash (<c>bash.exe -c</c>) or Windows PowerShell 5.1
/// (<c>-NoProfile -NonInteractive -Command</c>). stdout and stderr are interleaved as they arrive. The command and
/// everything it starts sit in a job of their own, terminated on timeout or cancellation; background processes it
/// leaves running stay in the session's job and end with the session.
/// </summary>
public static partial class ShellRunner
{
    static readonly TimeSpan DrainAfterExit = TimeSpan.FromMilliseconds(500);

    static ShellRunner() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static string DisplayName(ShellKind kind) => kind == ShellKind.Bash ? "Git Bash" : "Windows PowerShell 5.1";

    public static async Task<ShellResult> RunAsync(ShellConfig shell, string command, string workingFolder, TimeSpan timeout,
        IReadOnlyCollection<string> envRemove, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(shell.Path ?? throw new InvalidOperationException("No shell path is configured."))
        {
            WorkingDirectory = workingFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (shell.Kind == ShellKind.Bash)
        {
            // One pipe for both streams keeps their order exact.
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("exec 2>&1\n" + command);
        }
        else
        {
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) start.ArgumentList.Add(arg);
        }
        foreach (var name in envRemove) start.Environment.Remove(name);

        using var job = JobObject.Create(killOnClose: false);
        using var process = new Process { StartInfo = start };
        process.Start();
        job.TryAdd(process);
        process.StandardInput.Close();

        var encoding = shell.Kind == ShellKind.Bash
            ? new UTF8Encoding(false)
            : Encoding.GetEncoding((int)GetOEMCP());
        var output = new InterleavedOutput();
        using var stopReading = new CancellationTokenSource();
        var readers = Task.WhenAll(
            Pump(process.StandardOutput.BaseStream, encoding, output, stopReading.Token),
            Pump(process.StandardError.BaseStream, encoding, output, stopReading.Token));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            job.Terminate();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            timedOut = !cancellationToken.IsCancellationRequested;
        }

        // A background child can hold the pipes open; read what is there, then stop.
        await Task.WhenAny(readers, Task.Delay(DrainAfterExit, CancellationToken.None));
        stopReading.Cancel();
        try { await readers; } catch (OperationCanceledException) { }
        cancellationToken.ThrowIfCancellationRequested();

        int? exitCode = timedOut ? null : process.ExitCode;
        return new ShellResult(output.ToString(), exitCode, timedOut);
    }

    static async Task Pump(Stream stream, Encoding encoding, InterleavedOutput output, CancellationToken cancellationToken)
    {
        var decoder = encoding.GetDecoder();
        var bytes = new byte[8192];
        var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(bytes, cancellationToken)) > 0)
            {
                int count = decoder.GetChars(bytes, 0, read, chars, 0);
                output.Append(chars.AsSpan(0, count));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    // A console the child gets with CreateNoWindow uses the system OEM code page, which PowerShell 5.1 writes in.
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();

    sealed class InterleavedOutput
    {
        readonly StringBuilder _text = new();
        public void Append(ReadOnlySpan<char> chars) { lock (_text) _text.Append(chars); }
        public override string ToString() { lock (_text) return _text.ToString().Replace("\r\n", "\n"); }
    }
}
