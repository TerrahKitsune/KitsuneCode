using System.Text;
using KitsuneCode.Core.Config;

namespace KitsuneCode.Core.Tools;

/// <summary>
/// Keeps a tool result within the agent's line and byte limits: the model gets the head and tail plus a note, and
/// the whole output is saved in the session's log folder, where any agent may read it.
/// </summary>
public static class OutputTruncator
{
    public static ToolResult Apply(ToolResult result, OutputLimits limits, string logDir, string callId)
    {
        string text = result.Output;
        var lines = text.Split('\n');
        int bytes = Encoding.UTF8.GetByteCount(text);
        if (lines.Length <= limits.MaxLines && bytes <= limits.MaxBytes) return result;

        string path = Path.Combine(logDir, "tool-output", $"{callId}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));

        var head = Take(lines, limits.MaxLines / 2, limits.MaxBytes / 2);
        var tail = Take(Enumerable.Reverse(lines), Math.Min(limits.MaxLines / 2, lines.Length - head.Count), limits.MaxBytes / 2);
        tail.Reverse();
        int omitted = lines.Length - head.Count - tail.Count;
        var output = new StringBuilder();
        output.AppendJoin('\n', head);
        output.Append($"\n\n... {omitted} lines omitted ...\n\n");
        output.AppendJoin('\n', tail);
        output.Append($"\n\n(Output truncated: {lines.Length} lines, {bytes} bytes in total. Showing the first {head.Count} and last {tail.Count} lines. ")
            .Append($"The full output is in {path}; use read with offset/limit to page through it, or grep to search it.)");
        return result with { Output = output.ToString(), Truncated = true, FullOutputPath = path };
    }

    static List<string> Take(IEnumerable<string> lines, int maxLines, int maxBytes)
    {
        var taken = new List<string>();
        int bytes = 0;
        foreach (var line in lines)
        {
            int size = Encoding.UTF8.GetByteCount(line) + 1;
            if (taken.Count >= maxLines || (bytes + size > maxBytes && taken.Count > 0)) break;
            // A single huge line is cut rather than dropped.
            taken.Add(size > maxBytes ? line[..Math.Min(line.Length, maxBytes)] + "…" : line);
            bytes += size;
        }
        return taken;
    }
}
