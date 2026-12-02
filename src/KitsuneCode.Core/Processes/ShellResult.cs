namespace KitsuneCode.Core.Processes;

/// <summary>What a shell command did.</summary>
/// <param name="Output">What it wrote, stdout and stderr interleaved.</param>
/// <param name="ExitCode">Its exit code; null when it timed out.</param>
/// <param name="TimedOut">Whether it was killed for running too long.</param>
/// <param name="FullOutputPath">Set when the output outgrew memory: the file holding all of it, of which <paramref name="Output"/> is the head and tail.</param>
public sealed record ShellResult(string Output, int? ExitCode, bool TimedOut, string? FullOutputPath = null);
