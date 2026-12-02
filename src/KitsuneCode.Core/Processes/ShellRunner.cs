using System.Diagnostics;
using System.Text;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Processes;

/// <summary>
/// Runs one shell command as a fresh process: Git Bash (<c>bash.exe -c</c>; <c>bash -c</c> on Linux) or Windows PowerShell 5.1
/// (<c>-NoProfile -NonInteractive -Command</c>). stdout and stderr are interleaved as they arrive. The command and
/// everything it starts sit in a job of their own, terminated on timeout or cancellation; background processes it
/// leaves running stay in the session's job and end with the session.
/// </summary>
public static partial class ShellRunner
{
    private static readonly TimeSpan DrainAfterExit = TimeSpan.FromMilliseconds(500);

    public static string DisplayName(ShellKind kind) =>
        kind == ShellKind.PowerShell ? "Windows PowerShell 5.1" : OperatingSystem.IsWindows() ? "Git Bash" : "bash";

    public static async Task<ShellResult> RunAsync(
        ShellConfig shell,
        string command,
        string workingFolder,
        TimeSpan timeout,
        IReadOnlyCollection<string> envRemove,
        CancellationToken cancellationToken,
        string? spillPath = null)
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
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            {
                start.ArgumentList.Add(arg);
            }
        }
        ToolProcess.Prepare(start, envRemove);

        using var job = JobObject.Create(killOnClose: false);
        using var process = new Process { StartInfo = start };
        process.Start();
        job.TryAdd(process);
        process.StandardInput.Close();

        var encoding = shell.Kind == ShellKind.Bash || !OperatingSystem.IsWindows()
            ? new UTF8Encoding(false)
            : Text.LegacyEncodings.Get((int)NativeMethods.GetOEMCP());
        using var output = new InterleavedOutput(spillPath);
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
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            timedOut = !cancellationToken.IsCancellationRequested;
        }

        // A background child can hold the pipes open; read what is there, then stop.
        await Task.WhenAny(readers, Task.Delay(DrainAfterExit, CancellationToken.None));
        stopReading.Cancel();
        try
        {
            await readers;
        }
        catch (OperationCanceledException) { }
        cancellationToken.ThrowIfCancellationRequested();

        int? exitCode = timedOut ? null : process.ExitCode;
        string text = output.ToString();
        return new ShellResult(text, exitCode, timedOut, output.SpilledTo);
    }

    private static async Task Pump(Stream stream, Encoding encoding, InterleavedOutput output, CancellationToken cancellationToken)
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

    /// <summary>
    /// The output in arrival order, bounded in memory: past <see cref="MemoryLimit"/> characters it keeps the head and
    /// a rolling tail, and writes everything to <paramref name="spillPath"/> when one is given.
    /// </summary>
    internal sealed class InterleavedOutput(string? spillPath, long spillLimit = InterleavedOutput.DefaultSpillLimit) : IDisposable
    {
        public const int MemoryLimit = 1_000_000;
        public const long DefaultSpillLimit = 200_000_000;
        private const int Keep = MemoryLimit / 4;

        private readonly StringBuilder _head = new();
        private readonly StringBuilder _tail = new();
        private long _dropped;
        private long _spilled;
        private StreamWriter? _spill;
        private bool _spillStarted;
        private bool _spillStopped;
        private string? _spillNote;

        /// <summary>The file holding the whole output, once it has outgrown memory; none when the file was given up and holds only the start.</summary>
        public string? SpilledTo
        {
            get
            {
                lock (_head)
                {
                    return _spillStarted && !_spillStopped ? spillPath : null;
                }
            }
        }

        public void Append(ReadOnlySpan<char> chars)
        {
            lock (_head)
            {
                WriteToSpill(chars);
                if (!_spillStarted && _head.Length + chars.Length <= MemoryLimit && _tail.Length == 0)
                {
                    _head.Append(chars);
                    return;
                }
                if (!_spillStarted && !_spillStopped && spillPath is not null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(spillPath)!);
                        _spill = new StreamWriter(spillPath, false, new UTF8Encoding(false));
                        _spillStarted = true;
                        WriteToSpill(_head.ToString());
                        WriteToSpill(chars);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        StopSpill($"it could not be saved ({e.GetType().Name})");
                    }
                }
                if (_head.Length > Keep)
                {
                    _tail.Append(_head, Keep, _head.Length - Keep);
                    _head.Length = Keep;
                }
                _tail.Append(chars);
                if (_tail.Length > Keep * 2)
                {
                    int cut = _tail.Length - Keep;
                    _dropped += cut;
                    _tail.Remove(0, cut);
                }
            }
        }

        public override string ToString()
        {
            lock (_head)
            {
                _spill?.Flush();
                if (_dropped == 0)
                {
                    return (_head.ToString() + _tail).Replace("\r\n", "\n");
                }

                string where = !_spillStarted ? (_spillNote is null ? string.Empty : $"; {_spillNote}") : _spillNote is null ? $"; the whole output is in {spillPath}" : $"; the start of the output is in {spillPath} ({_spillNote})";
                return $"{_head}\n\n… {_dropped} characters not kept{where} …\n\n{_tail}".Replace("\r\n", "\n");
            }
        }

        public void Dispose()
        {
            lock (_head)
            {
                _spill?.Dispose();
            }
        }

        /// <summary>
        /// Writes to the spill file. A file that can't be written, or has grown past the spill limit, is given up: the command goes on
        /// (a reader that stopped would leave it blocked on a full pipe until its timeout) and the output says so.
        /// </summary>
        private void WriteToSpill(ReadOnlySpan<char> chars)
        {
            if (_spill is null)
            {
                return;
            }

            if (_spilled + chars.Length > spillLimit)
            {
                StopSpill($"the file stops at {spillLimit / 1_000_000.0:0.##} million characters");
                return;
            }
            try
            {
                _spill.Write(chars);
                _spilled += chars.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                StopSpill($"it could not be written ({e.GetType().Name})");
            }
        }

        private void StopSpill(string why)
        {
            _spillNote = why;
            _spillStopped = true;
            try
            {
                _spill?.Dispose();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _spill = null;
        }
    }
}
