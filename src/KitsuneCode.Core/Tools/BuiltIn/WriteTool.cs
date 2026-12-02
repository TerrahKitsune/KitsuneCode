// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class WriteTool(FileReadTracker tracker) : ITool, IPathTool
{
    public string Name => "write";

    public string Description => """
        Writes a file to the local filesystem.

        Usage:
        - This tool will overwrite the existing file if there is one at the provided path.
        - If this is an existing file, you MUST use the read tool first to read the file's contents. This tool will fail if you did not read the file first.
        - ALWAYS prefer editing existing files in the codebase. NEVER write new files unless explicitly required.
        - NEVER proactively create documentation files (*.md) or README files. Only create documentation files if explicitly requested by the User.
        - Only use emojis if the user explicitly requests it. Avoid writing emojis to files unless asked.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "content": { "type": "string", "description": "The content to write to the file" },
            "filePath": { "type": "string", "description": "The absolute path to the file to write (a relative path resolves against the working folder)" }
          },
          "required": ["content", "filePath"]
        }
        """);

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        ToolArgs.OptionalString(input, "filePath") is { } p ? [ToolPaths.Resolve(p, workingFolder)] : [];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string path = ToolPaths.Resolve(ToolArgs.String(input, "filePath"), context.WorkingFolder);
        string content = ToolArgs.String(input, "content");
        if (Directory.Exists(path))
        {
            return Task.FromResult(ToolResult.Error($"{path} is a directory."));
        }

        if (tracker.CheckCanChange(path) is { } refusal)
        {
            return Task.FromResult(ToolResult.Error(refusal));
        }

        bool existed = File.Exists(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, TextFile.EncodingOf(path));
        tracker.MarkRead(path);
        return Task.FromResult(new ToolResult(existed ? $"Wrote {path}." : $"Created {path}."));
    }
}
