// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class GlobTool : ITool, IPathTool
{
    private const int Limit = 100;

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
        if (!Directory.Exists(root))
        {
            return Task.FromResult(ToolResult.Error($"Directory not found: {root}"));
        }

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
        catch (RegexMatchTimeoutException)
        {
            return Task.FromResult(ToolResult.Error("The pattern took too long to match."));
        }
        string note = ToolPaths.SkippedNote(skipped);
        if (matches.Count == 0)
        {
            return Task.FromResult(new ToolResult("No files found" + note));
        }

        var output = string.Join("\n", matches.Take(Limit));
        if (matches.Count > Limit)
        {
            output += $"\n\n(Results are truncated: showing {Limit} of {matches.Count}. Consider using a more specific path or pattern.)";
        }

        return Task.FromResult(new ToolResult(output + note));
    }
}
