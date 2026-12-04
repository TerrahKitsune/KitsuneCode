// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class EditTool(FileReadTracker tracker) : ITool, IPathTool
{
    public string Name => "edit";

    public string Description => """
        Performs exact string replacements in files.

        Usage:
        - You must use your `read` tool at least once in the conversation before editing. This tool will error if you attempt an edit without reading the file.
        - When editing text from read tool output, ensure you preserve the exact indentation (tabs/spaces) as it appears AFTER the line number prefix. The line number prefix format is: line number + colon + space (e.g., `1: `). Everything after that space is the actual file content to match. Never include any part of the line number prefix in the oldString or newString.
        - ALWAYS prefer editing existing files in the codebase. NEVER write new files unless explicitly required.
        - Only use emojis if the user explicitly requests it. Avoid adding emojis to files unless asked.
        - The edit will FAIL if `oldString` is not found in the file with an error "oldString not found in content".
        - The edit will FAIL if `oldString` is found multiple times in the file with an error "Found multiple matches for oldString. Provide more surrounding lines in oldString to identify the correct match." Either provide a larger string with more surrounding context to make it unique or use `replaceAll` to change every instance of `oldString`.
        - Use `replaceAll` for replacing and renaming strings across the file. This parameter is useful if you want to rename a variable for instance.
        - An empty `oldString` creates a new file with `newString` as its content.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "filePath": { "type": "string", "description": "The absolute path to the file to modify (a relative path resolves against the working folder)" },
            "oldString": { "type": "string", "description": "The text to replace" },
            "newString": { "type": "string", "description": "The text to replace it with (must be different from oldString)" },
            "replaceAll": { "type": "boolean", "description": "Replace all occurrences of oldString (default false)" }
          },
          "required": ["filePath", "oldString", "newString"]
        }
        """);

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        ToolArgs.OptionalString(input, "filePath") is { } p ? [ToolPaths.Resolve(p, workingFolder)] : [];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string path = ToolPaths.Resolve(ToolArgs.String(input, "filePath"), context.WorkingFolder);
        string oldString = ToolArgs.String(input, "oldString");
        string newString = ToolArgs.String(input, "newString");
        bool replaceAll = ToolArgs.OptionalBool(input, "replaceAll");
        return Task.FromResult(Edit(path, oldString, newString, replaceAll));
    }

    private static IEnumerable<(string Old, string New)> LineEndingVariants(string oldString, string newString)
    {
        yield return (oldString, newString);
        string lf = oldString.Replace("\r\n", "\n"), newLf = newString.Replace("\r\n", "\n");
        yield return (lf.Replace("\n", "\r\n"), newLf.Replace("\n", "\r\n"));
        yield return (lf, newLf);
    }

    /// <summary>
    /// The line ending where <paramref name="matched"/> first is in the file: the first one in it or after it, else the last one
    /// before it. Null for a file with no line break. A file may mix line endings, so it is asked of the place, not of the file.
    /// </summary>
    private static string? LineEndingAt(string content, string matched)
    {
        int start = content.IndexOf(matched, StringComparison.Ordinal);
        int lineFeed = content.IndexOf('\n', start);
        if (lineFeed < 0)
        {
            lineFeed = content.LastIndexOf('\n', start);
        }

        if (lineFeed < 0)
        {
            return null;
        }

        return lineFeed > 0 && content[lineFeed - 1] == '\r' ? "\r\n" : "\n";
    }

    private static string ReplaceFirst(string text, string oldString, string newString)
    {
        int at = text.IndexOf(oldString, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, at), newString, text.AsSpan(at + oldString.Length));
    }

    private ToolResult Edit(string path, string oldString, string newString, bool replaceAll)
    {
        if (oldString == newString)
        {
            return ToolResult.Error("oldString and newString are the same; there is nothing to change.");
        }

        if (oldString.Length == 0)
        {
            if (File.Exists(path))
            {
                return ToolResult.Error($"{path} already exists; an empty oldString only creates new files.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, newString, new UTF8Encoding(false));
            tracker.MarkRead(path);
            return new ToolResult($"Created {path}.");
        }
        if (!File.Exists(path))
        {
            return ToolResult.Error($"File not found: {path}");
        }

        if (tracker.CheckCanChange(path) is { } refusal)
        {
            return ToolResult.Error(refusal);
        }

        if (TextFile.Read(path) is not var (content, encoding))
        {
            return ToolResult.Error($"{path} isn't UTF-8 and has no byte order mark; edit won't rewrite it and risk changing its encoding.");
        }

        // The strings as given, then in the file's line endings (the read tool shows lines without "\r").
        string? matched = null;
        int count = 0;
        foreach (var (from, to) in LineEndingVariants(oldString, newString))
        {
            count = Regex.Matches(content, Regex.Escape(from)).Count;
            if (count == 0)
            {
                continue;
            }

            (oldString, newString, matched) = (from, to, from);
            break;
        }
        if (matched is null)
        {
            return ToolResult.Error("oldString not found in content");
        }

        if (count > 1 && !replaceAll)
        {
            return ToolResult.Error("Found multiple matches for oldString. Provide more surrounding lines in oldString to identify the correct match.");
        }

        // An oldString of one line matches as given, whatever line endings the new text was written with.
        if (LineEndingAt(content, oldString) is { } ending)
        {
            newString = newString.Replace("\r\n", "\n").Replace("\n", ending);
        }

        string updated = replaceAll ? content.Replace(oldString, newString, StringComparison.Ordinal) : ReplaceFirst(content, oldString, newString);
        File.WriteAllText(path, updated, encoding);
        tracker.MarkRead(path);
        return new ToolResult(count == 1 ? $"Edited {path}." : $"Edited {path}: replaced {count} occurrences.");
    }
}
