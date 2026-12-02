// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <param name="maxDuration">How long a search may run before it stops with what it has; 30 seconds when null.</param>
public sealed class GrepTool(TimeSpan? maxDuration = null) : ITool, IPathTool
{
    private const int Limit = 100;
    private const int MaxLineLength = 2000;
    private readonly TimeSpan _maxDuration = maxDuration ?? TimeSpan.FromSeconds(30);

    public string Name => "grep";

    public string Description => """
        - Fast content search tool that works with any codebase size
        - Searches file contents using regular expressions (.NET syntax)
        - Supports full regex syntax (eg. "log.*Error", "function\s+\w+", etc.)
        - Filter files by pattern with the include parameter (eg. "*.js", "*.{ts,tsx}")
        - Returns file paths and line numbers with matching lines, files sorted by modification time, newest first
        - Use this tool when you need to find files containing specific patterns
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "The regex pattern to search for in file contents" },
            "path": { "type": "string", "description": "The directory to search in. Defaults to the working folder; a relative path resolves against it." },
            "include": { "type": "string", "description": "File pattern to include in the search (e.g. \"*.js\", \"*.{ts,tsx}\")" }
          },
          "required": ["pattern"]
        }
        """);

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        [ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? workingFolder, workingFolder)];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string root = ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? context.WorkingFolder, context.WorkingFolder);
        Regex pattern;
        try
        {
            pattern = new Regex(ToolArgs.String(input, "pattern"), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException e)
        {
            return Task.FromResult(ToolResult.Error($"Invalid regex: {e.Message}"));
        }
        string? includeText = ToolArgs.OptionalString(input, "include");
        var include = includeText is null ? null : ToolPaths.Glob(includeText);

        if (!File.Exists(root) && !Directory.Exists(root))
        {
            return Task.FromResult(ToolResult.Error($"Path not found: {root}"));
        }

        List<string> skipped = [];
        IEnumerable<string> files = File.Exists(root) ? [root] : ToolPaths.Files(root, named: ToolPaths.NamedFolders.From(includeText), skipped: skipped, cancellationToken: cancellationToken);

        // Only what can be shown is kept; the rest is counted.
        var hits = new List<(string File, DateTime Time, List<(int Line, string Text)> Lines)>();
        int total = 0;
        var clock = Stopwatch.StartNew();
        bool stopped = false;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (clock.Elapsed > _maxDuration)
            {
                stopped = true;
                break;
            }

            // A pattern with a / is matched against the path from the search root, as glob does; one without, against the file name.
            if (include is not null && !include.IsMatch(includeText!.Contains('/') || includeText.Contains('\\') ? ToolPaths.Relative(Directory.Exists(root) ? root : Path.GetDirectoryName(root)!, file) : Path.GetFileName(file)))
            {
                continue;
            }

            if (ToolPaths.LooksBinary(file))
            {
                continue;
            }

            List<(int, string)> lines = [];
            int number = 0, matched = 0;
            try
            {
                foreach (var line in File.ReadLines(file))
                {
                    number++;
                    if (!pattern.IsMatch(line))
                    {
                        continue;
                    }

                    matched++;
                    if (lines.Count < Limit)
                    {
                        lines.Add((number, line.Length > MaxLineLength ? line[..MaxLineLength] + "..." : line));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                continue;
            }
            if (matched == 0)
            {
                continue;
            }

            total += matched;
            hits.Add((file, File.GetLastWriteTimeUtc(file), lines));
        }
        string note = ToolPaths.SkippedNote(skipped) + (stopped ? $"\n\n(The search stopped after {_maxDuration.TotalSeconds:0.###} seconds; the results are partial.)" : string.Empty);
        if (total == 0)
        {
            return Task.FromResult(new ToolResult("No files found" + note));
        }

        var output = new StringBuilder($"Found {total} matches\n");
        int shown = 0;
        foreach (var (file, _, lines) in hits.OrderByDescending(h => h.Time))
        {
            if (shown >= Limit)
            {
                break;
            }

            output.Append($"\n{file}:\n");
            foreach (var (line, text) in lines.Take(Limit - shown))
            {
                output.Append($"  Line {line}: {text}\n");
                shown++;
            }
        }
        if (shown < total)
        {
            output.Append($"\n(Results are truncated: showing {shown} of {total} matches. Consider using a more specific path or pattern.)");
        }

        return Task.FromResult(new ToolResult(output.ToString().TrimEnd() + note));
    }
}
