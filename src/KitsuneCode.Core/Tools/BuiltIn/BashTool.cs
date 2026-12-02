// Tool name, parameters and description follow opencode's bash/shell tool (MIT, https://github.com/anomalyco/opencode);
// the texts they were adapted from are in docs/opencode-tools-reference.md.
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class BashTool(ShellConfig shell, IReadOnlyCollection<string> envRemove, OutputLimits limits) : ITool
{
    private const int DefaultTimeoutMs = 120000;
    private const int MaxTimeoutMs = 600000;

    public ShellKind Shell => shell.Kind;

    public string Name => "bash";

    public string Description => shell.Kind == ShellKind.Bash ? BashDescription : PowerShellDescription;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "The command to execute" },
            "timeout": { "type": "integer", "description": "Optional timeout in milliseconds" },
            "workdir": { "type": "string", "description": "The working directory to run the command in. Defaults to the current directory. Use this instead of 'cd' commands." },
            "description": { "type": "string", "description": "Clear, concise description of what this command does in 5-10 words. Examples:\nInput: ls\nOutput: Lists files in current directory\n\nInput: git status\nOutput: Shows working tree status\n\nInput: npm install\nOutput: Installs package dependencies\n\nInput: mkdir foo\nOutput: Creates directory 'foo'" }
          },
          "required": ["command"]
        }
        """);

    private string Common => $$"""
        Before executing the command, please follow these steps:

        1. Directory Verification:
           - If the command will create new directories or files, first use the list tool to verify the parent directory exists and is the correct location

        2. Command Execution:
           - Always quote file paths that contain spaces with double quotes (e.g., cd "path with spaces/file.txt")
           - After ensuring proper quoting, execute the command.
           - Capture the output of the command.

        Usage notes:
          - The command argument is required.
          - Each call runs in a fresh process: no state (current directory, variables) carries over between calls.
          - You can specify an optional timeout in milliseconds (up to {{MaxTimeoutMs}}ms / 10 minutes). If not specified, commands will time out after {{DefaultTimeoutMs}}ms (2 minutes).
          - It is very helpful if you write a clear, concise description of what this command does in 5-10 words.
          - If the output exceeds {{limits.MaxLines}} lines or {{limits.MaxBytes}} bytes, it will be truncated and the full output will be written to a file. You can use read with offset/limit to read specific sections or grep to search the full content.
          - Avoid using this tool to search, read, edit or write files: use the glob, grep, read, edit and write tools instead.
          - Use the workdir parameter instead of `cd <directory> && <command>`.
          - Put throwaway files in the Scratchpad folder named in the environment, not in the project and not in a temp folder.
        """;

    private string BashDescription => OperatingSystem.IsWindows() ? GitBashDescription : LinuxBashDescription;

    private string GitBashDescription => $$"""
        Executes a given command in Git Bash on Windows (Git for Windows' bash), with optional timeout.

        {{Common}}
          - When issuing multiple commands, use ';' or '&&' to separate them. DO NOT use newlines (newlines are ok in quoted strings).
          - Windows paths work in the forms C:/Users/... and /c/Users/...
        """;

    private string LinuxBashDescription => $$"""
        Executes a given command in bash on Linux, with optional timeout.

        {{Common}}
          - When issuing multiple commands, use ';' or '&&' to separate them. DO NOT use newlines (newlines are ok in quoted strings).
        """;

    private string PowerShellDescription => $$"""
        Executes a given command in Windows PowerShell 5.1, with optional timeout.

        {{Common}}

        # Windows PowerShell (5.1) shell notes
        - There is no `&&` or `||`. Use `cmd1; if ($?) { cmd2 }` to chain dependent commands, and ';' otherwise.
        - Use double quotes for interpolated strings ("Hello $name"), single quotes for verbatim strings.
        - Prefer full cmdlet names like Get-ChildItem, Set-Content, Remove-Item and New-Item over aliases.
        - To call a native executable whose path contains spaces, use the call operator: & "path/to/exe" args.
        """;

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string command = ToolArgs.String(input, "command");
        int timeoutMs = Math.Clamp(ToolArgs.OptionalInt(input, "timeout") ?? DefaultTimeoutMs, 1, MaxTimeoutMs);
        string workdir = ToolArgs.OptionalString(input, "workdir") is { } dir ? ToolPaths.Resolve(dir, context.WorkingFolder) : context.WorkingFolder;
        if (!Directory.Exists(workdir))
        {
            return ToolResult.Error($"Working directory not found: {workdir}");
        }

        string spill = Path.Combine(context.SessionLogDir, "tool-output", ToolPaths.SafeFileName(context.CallId) + ".full.txt");
        var result = await ShellRunner.RunAsync(shell, command, workdir, TimeSpan.FromMilliseconds(timeoutMs), envRemove, cancellationToken, spill);
        string output = result.Output.TrimEnd('\n');

        // When the output outgrew memory the whole of it is in the spill file; the truncator points the model there.
        if (result.TimedOut)
        {
            return ToolResult.Error($"{output}\n\n(Command timed out after {timeoutMs} ms and was stopped.)".TrimStart()) with { FullOutputPath = result.FullOutputPath };
        }

        if (result.ExitCode != 0)
        {
            return new ToolResult($"{output}\n\n(Exit code {result.ExitCode})".TrimStart()) { FullOutputPath = result.FullOutputPath };
        }

        return new ToolResult(output.Length == 0 ? "(no output)" : output) { FullOutputPath = result.FullOutputPath };
    }
}
