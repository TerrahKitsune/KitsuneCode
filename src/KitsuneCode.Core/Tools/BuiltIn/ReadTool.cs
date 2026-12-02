// Tool names, parameters and descriptions follow opencode's (MIT, https://github.com/anomalyco/opencode); the texts
// they were adapted from are in docs/opencode-tools-reference.md.
using System.Text;
using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed class ReadTool(FileReadTracker tracker, int maxBytes) : ITool, IPathTool
{
    public const int DefaultLimit = 2000;
    private const int MaxLineLength = 2000;

    /// <summary>How much of an image file is enough to read its size.</summary>
    private const int HeaderBytes = 256 * 1024;

    public string Name => "read";

    public string Description => """
        Read a file or directory from the local filesystem. If the path does not exist, an error is returned.

        Usage:
        - The filePath parameter should be an absolute path; a relative path resolves against the working folder.
        - By default, this tool returns up to 2000 lines from the start of the file.
        - The offset parameter is the line number to start from (1-indexed).
        - To read later sections, call this tool again with a larger offset.
        - Use the grep tool to find specific content in large files or files with long lines.
        - If you are unsure of the correct file path, use the glob tool to look up filenames by glob pattern.
        - Contents are returned with each line prefixed by its line number as `<line>: <content>`. For example, if a file has contents "foo\n", you will receive "1: foo\n". For directories, entries are returned one per line (without line numbers) with a trailing `/` for subdirectories.
        - Any line longer than 2000 characters is truncated.
        - Avoid tiny repeated slices (30 line chunks). If you need more context, read a larger window.
        - Image files (png, jpg, gif, webp) are returned as images: a model that can see images sees them, others get a note that it is an image.
        - Other binary files (PDFs, executables) can't be read.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "filePath": { "type": "string", "description": "The absolute path to the file or directory to read (a relative path resolves against the working folder)" },
            "offset": { "type": "integer", "description": "The line number to start reading from (1-indexed)" },
            "limit": { "type": "integer", "description": "The maximum number of lines to read (defaults to 2000)" }
          },
          "required": ["filePath"]
        }
        """);

    /// <summary>The image type of a file by its extension, or null when it isn't one of the image files read returns.</summary>
    public static string? ImageMimeType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => null,
    };

    public IEnumerable<string> Paths(JsonElement input, string workingFolder) =>
        ToolArgs.OptionalString(input, "filePath") is { } p ? [ToolPaths.Resolve(p, workingFolder)] : [];

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string path = ToolPaths.Resolve(ToolArgs.String(input, "filePath"), context.WorkingFolder);
        int offset = Math.Max(1, ToolArgs.OptionalInt(input, "offset") ?? 1);
        int limit = Math.Clamp(ToolArgs.OptionalInt(input, "limit") ?? DefaultLimit, 1, DefaultLimit);

        if (Directory.Exists(path))
        {
            return Task.FromResult(ReadDirectory(path, offset, limit));
        }

        if (!File.Exists(path))
        {
            return Task.FromResult(ToolResult.Error($"File not found: {path}"));
        }

        if (ImageMimeType(path) is { } mime)
        {
            return Task.FromResult(ReadImage(path, mime, context));
        }

        if (ToolPaths.LooksBinary(path))
        {
            return Task.FromResult(ToolResult.Error($"Cannot read binary file: {path}"));
        }

        // The file is read line by line and only the requested page is kept: a huge log read at offset 1 is not held in memory.
        var page = new List<string>();
        int total = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (total >= offset - 1 && page.Count < limit)
            {
                page.Add(line);
            }

            total++;
        }
        tracker.MarkRead(path);
        if (total == 0)
        {
            return Task.FromResult(new ToolResult("(File is empty)"));
        }

        if (offset > total)
        {
            return Task.FromResult(ToolResult.Error($"Offset {offset} is past the end of the file ({total} lines)."));
        }

        var output = new StringBuilder();
        int last = offset - 1;
        for (int i = offset - 1; i < total && i < offset - 1 + limit; i++)
        {
            string text = page[i - (offset - 1)];
            string line = text.Length > MaxLineLength ? text[..MaxLineLength] + "..." : text;
            string numbered = $"{i + 1}: {line}\n";
            if (output.Length + numbered.Length > maxBytes && output.Length > 0)
            {
                break;
            }

            output.Append(numbered);
            last = i + 1;
        }
        output.Append(last < total
            ? $"\n(Showing lines {offset}-{last} of {total}. Use offset={last + 1} to read more.)"
            : $"\n(End of file - total {total} lines)");
        return Task.FromResult(new ToolResult(output.ToString()));
    }

    /// <summary>
    /// An image file as a tool result the way MCP images are: a copy in the session's log folder, sent to vision
    /// models; other models, and images over the size limit, get the placeholder text and a note.
    /// </summary>
    private static ToolResult ReadImage(string path, string mime, ToolContext context)
    {
        long length = new FileInfo(path).Length;
        ToolImage image;
        if (length > ToolImage.MaxSendBytes)
        {
            // Too big to send: only the start is read, which holds the size.
            var head = new byte[Math.Min(length, HeaderBytes)];
            using (var stream = File.OpenRead(path))
            {
                stream.ReadExactly(head);
            }

            var (width, height) = ToolImage.Dimensions(head);
            image = new ToolImage(path, mime, width, height, length);
        }
        else
        {
            image = ToolImage.Save(File.ReadAllBytes(path), mime, context.SessionLogDir, context.CallId, 1);
        }

        string note = image.TooLargeToSend
            ? $"Image file {path} ({image.Bytes / (1024.0 * 1024.0):0.0} MB) is over the {ToolImage.MaxSendBytes / (1024 * 1024)} MB limit, so it is not sent."
            : $"Image file {path} ({image.Size}).";
        return new ToolResult($"{image.Placeholder}\n{note}") { Images = [image] };
    }

    private static ToolResult ReadDirectory(string path, int offset, int limit)
    {
        var entries = Directory.EnumerateFileSystemEntries(path)
            .Select(e => Directory.Exists(e) ? Path.GetFileName(e) + "/" : Path.GetFileName(e))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        var page = entries.Skip(offset - 1).Take(limit).ToList();
        string more = offset - 1 + page.Count < entries.Count ? $"\n(Showing entries {offset}-{offset - 1 + page.Count} of {entries.Count}. Use offset={offset + page.Count} to read more.)" : string.Empty;
        return new ToolResult(string.Join("\n", page) + more);
    }
}
