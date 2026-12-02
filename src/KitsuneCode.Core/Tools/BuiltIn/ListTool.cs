// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class ListTool : ITool, IPathTool
{
    private const int Limit = 100;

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
        if (!Directory.Exists(root))
        {
            return Task.FromResult(ToolResult.Error($"Directory not found: {root}"));
        }

        var ignore = ToolArgs.OptionalStrings(input, "ignore").Select(ToolPaths.Glob).ToList();
        bool Ignored(string path) => ignore.Any(g => g.IsMatch(ToolPaths.Relative(root, path)) || g.IsMatch(ToolPaths.Relative(root, path) + "/"));

        List<string> skipped = [];
        List<string> files;
        try
        {
            files = ToolPaths.Files(root, Ignored, null, skipped, cancellationToken).Where(f => !Ignored(f)).Take(Limit + 1).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return Task.FromResult(ToolResult.Error("An ignore pattern took too long to match."));
        }
        bool truncated = files.Count > Limit;
        if (truncated)
        {
            files.RemoveAt(Limit);
        }

        var tree = new Folder();
        foreach (var file in files)
        {
            var parts = ToolPaths.Relative(root, file).Split('/');
            var folder = tree;
            foreach (var name in parts[..^1])
            {
                if (!folder.Folders.TryGetValue(name, out var sub))
                {
                    folder.Folders[name] = sub = new Folder();
                }

                folder = sub;
            }
            folder.Files.Add(parts[^1]);
        }
        var output = new StringBuilder($"{root}{Path.DirectorySeparatorChar}\n");
        tree.Render(output, 1);
        if (truncated)
        {
            output.Append($"\n(Showing the first {Limit} files. Use a more specific path, or glob, to see more.)");
        }

        return Task.FromResult(new ToolResult(output.ToString().TrimEnd() + ToolPaths.SkippedNote(skipped)));
    }

    /// <summary>Renders as a tree: folders first by name, then files, two spaces per level.</summary>
    private sealed class Folder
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
            foreach (var file in Files.Order(StringComparer.OrdinalIgnoreCase))
            {
                output.Append(indent).Append(file).Append('\n');
            }
        }
    }
}
