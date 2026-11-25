// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class ListTool : ITool, IPathTool
{
    const int Limit = 100;

    public string Name => "list";

    public string Description => """
        Lists files and directories in a given path. The path parameter should be absolute (a relative path resolves against the working folder); omit it to use the working folder. You can optionally provide an array of glob patterns to ignore with the ignore parameter. You should generally prefer the glob and grep tools, if you know which directories to search.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "The absolute path to the directory to list (a relative path resolves against the working folder)" },
            "ignore": { "type": "array", "items": { "type": "string" }, "description": "List of glob patterns to ignore" }
          }
        }
        """);

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        [ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? workingFolder, workingFolder)];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string root = ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? context.WorkingFolder, context.WorkingFolder);
        if (!Directory.Exists(root)) return Task.FromResult(ToolResult.Error($"Directory not found: {root}"));
        var ignore = ToolArgs.OptionalStrings(input, "ignore").Select(ToolPaths.Glob).ToList();
        bool Ignored(string path) => ignore.Any(g => g.IsMatch(ToolPaths.Relative(root, path)) || g.IsMatch(ToolPaths.Relative(root, path) + "/"));

        List<string> skipped = [];
        List<string> files;
        try { files = ToolPaths.Files(root, Ignored, null, skipped, cancellationToken).Where(f => !Ignored(f)).Take(Limit + 1).ToList(); }
        catch (RegexMatchTimeoutException) { return Task.FromResult(ToolResult.Error("An ignore pattern took too long to match.")); }
        bool truncated = files.Count > Limit;
        if (truncated) files.RemoveAt(Limit);

        var tree = new Folder();
        foreach (var file in files)
        {
            var parts = ToolPaths.Relative(root, file).Split('/');
            var folder = tree;
            foreach (var name in parts[..^1])
            {
                if (!folder.Folders.TryGetValue(name, out var sub)) folder.Folders[name] = sub = new Folder();
                folder = sub;
            }
            folder.Files.Add(parts[^1]);
        }
        var output = new StringBuilder($"{root}{Path.DirectorySeparatorChar}\n");
        tree.Render(output, 1);
        if (truncated) output.Append($"\n(Showing the first {Limit} files. Use a more specific path, or glob, to see more.)");
        return Task.FromResult(new ToolResult(output.ToString().TrimEnd() + ToolPaths.SkippedNote(skipped)));
    }

    /// <summary>Renders as a tree: folders first by name, then files, two spaces per level.</summary>
    sealed class Folder
    {
        public SortedDictionary<string, Folder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Files { get; } = [];

        public void Render(StringBuilder output, int depth)
        {
            string indent = new(' ', depth * 2);
            foreach (var (name, folder) in Folders)
            {
                output.Append(indent).Append(name).Append("/\n");
                folder.Render(output, depth + 1);
            }
            foreach (var file in Files.Order(StringComparer.OrdinalIgnoreCase)) output.Append(indent).Append(file).Append('\n');
        }
    }
}

public sealed class GlobTool : ITool, IPathTool
{
    const int Limit = 100;

    public string Name => "glob";

    public string Description => """
        - Fast file pattern matching tool that works with any codebase size
        - Supports glob patterns like "**/*.js" or "src/**/*.ts"
        - Returns matching file paths sorted by modification time, newest first
        - Use this tool when you need to find files by name patterns
        - You have the capability to call multiple tools in a single response. It is always better to speculatively perform multiple searches as a batch that are potentially useful.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "The glob pattern to match files against" },
            "path": { "type": "string", "description": "The directory to search in. If not specified, the working folder will be used; a relative path resolves against it. IMPORTANT: Omit this field to use the default directory. DO NOT enter \"undefined\" or \"null\" - simply omit it for the default behavior. Must be a valid directory path if provided." }
          },
          "required": ["pattern"]
        }
        """);

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        [ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? workingFolder, workingFolder)];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string root = ToolPaths.Resolve(ToolArgs.OptionalString(input, "path") ?? context.WorkingFolder, context.WorkingFolder);
        if (!Directory.Exists(root)) return Task.FromResult(ToolResult.Error($"Directory not found: {root}"));
        string globPattern = ToolArgs.String(input, "pattern");
        var glob = ToolPaths.Glob(globPattern);
        List<string> skipped = [];
        List<string> matches;
        try
        {
            matches = ToolPaths.Files(root, named: ToolPaths.NamedFolders.From(globPattern), skipped: skipped, cancellationToken: cancellationToken)
                .Where(f => glob.IsMatch(ToolPaths.Relative(root, f)))
                .Select(f => (Path: f, Time: File.GetLastWriteTimeUtc(f)))
                .OrderByDescending(f => f.Time)
                .Select(f => f.Path)
                .ToList();
        }
        catch (RegexMatchTimeoutException) { return Task.FromResult(ToolResult.Error("The pattern took too long to match.")); }
        string note = ToolPaths.SkippedNote(skipped);
        if (matches.Count == 0) return Task.FromResult(new ToolResult("No files found" + note));
        var output = string.Join("\n", matches.Take(Limit));
        if (matches.Count > Limit) output += $"\n\n(Results are truncated: showing {Limit} of {matches.Count}. Consider using a more specific path or pattern.)";
        return Task.FromResult(new ToolResult(output + note));
    }
}

/// <param name="maxDuration">How long a search may run before it stops with what it has; 30 seconds when null.</param>
public sealed class GrepTool(TimeSpan? maxDuration = null) : ITool, IPathTool
{
    const int Limit = 100;
    const int MaxLineLength = 2000;
    readonly TimeSpan _maxDuration = maxDuration ?? TimeSpan.FromSeconds(30);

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
        try { pattern = new Regex(ToolArgs.String(input, "pattern"), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)); }
        catch (ArgumentException e) { return Task.FromResult(ToolResult.Error($"Invalid regex: {e.Message}")); }
        string? includeText = ToolArgs.OptionalString(input, "include");
        var include = includeText is null ? null : ToolPaths.Glob(includeText);

        if (!File.Exists(root) && !Directory.Exists(root)) return Task.FromResult(ToolResult.Error($"Path not found: {root}"));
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
            if (clock.Elapsed > _maxDuration) { stopped = true; break; }
            // A pattern with a / is matched against the path from the search root, as glob does; one without, against the file name.
            if (include is not null && !include.IsMatch(includeText!.Contains('/') || includeText.Contains('\\') ? ToolPaths.Relative(Directory.Exists(root) ? root : Path.GetDirectoryName(root)!, file) : Path.GetFileName(file))) continue;
            if (ToolPaths.LooksBinary(file)) continue;
            List<(int, string)> lines = [];
            int number = 0, matched = 0;
            try
            {
                foreach (var line in File.ReadLines(file))
                {
                    number++;
                    if (!pattern.IsMatch(line)) continue;
                    matched++;
                    if (lines.Count < Limit) lines.Add((number, line.Length > MaxLineLength ? line[..MaxLineLength] + "..." : line));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { continue; }
            if (matched == 0) continue;
            total += matched;
            hits.Add((file, File.GetLastWriteTimeUtc(file), lines));
        }
        string note = ToolPaths.SkippedNote(skipped) + (stopped ? $"\n\n(The search stopped after {_maxDuration.TotalSeconds:0.###} seconds; the results are partial.)" : "");
        if (total == 0) return Task.FromResult(new ToolResult("No files found" + note));

        var output = new StringBuilder($"Found {total} matches\n");
        int shown = 0;
        foreach (var (file, _, lines) in hits.OrderByDescending(h => h.Time))
        {
            if (shown >= Limit) break;
            output.Append($"\n{file}:\n");
            foreach (var (line, text) in lines.Take(Limit - shown))
            {
                output.Append($"  Line {line}: {text}\n");
                shown++;
            }
        }
        if (shown < total) output.Append($"\n(Results are truncated: showing {shown} of {total} matches. Consider using a more specific path or pattern.)");
        return Task.FromResult(new ToolResult(output.ToString().TrimEnd() + note));
    }
}
