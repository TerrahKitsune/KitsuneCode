using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>What a permission prompt shows for a tool call: readable text, for display only (never sent to the model).</summary>
public static class PermissionText
{
    /// <summary>Lines of file content or edit text shown before "… N more lines".</summary>
    public const int PreviewLines = 15;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Describe(string tool, JsonElement input, string workingFolder)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return input.ValueKind == JsonValueKind.Undefined ? string.Empty : JsonSerializer.Serialize(input, Indented);
        }

        switch (tool)
        {
            case "write" when String(input, "filePath") is { } path:
                return Where(path, workingFolder) + "\n\n" + Preview(String(input, "content") ?? string.Empty);
            case "edit" when String(input, "filePath") is { } path:
                var text = new StringBuilder(Where(path, workingFolder));
                if (input.TryGetProperty("replaceAll", out var all) && all.ValueKind == JsonValueKind.True)
                {
                    text.Append("  (every match)");
                }

                string old = String(input, "oldString") ?? string.Empty;
                text.Append(old.Length == 0 ? "\n\nNew file with:\n" : "\n\nReplace:\n").Append(old.Length == 0 ? string.Empty : Preview(old) + "\n\nwith:\n")
                    .Append(Preview(String(input, "newString") ?? string.Empty));
                return text.ToString();
            case "bash" when String(input, "command") is { } command:
                // A command runs where its workdir says, which may be outside the folder the prompt would otherwise be taken to mean.
                return String(input, "workdir") is { Length: > 0 } workdir && WhereOrNull(workdir, workingFolder) is { } place ? $"In {place}:\n{command}" : command;
            case "session_answer" when String(input, "child") is { } child:
                return $"Child {child} ({String(input, "agent") ?? "unknown agent"}) asked:\n{String(input, "asked")}\n\nThe coordinator chose: {String(input, "coordinatorChose")}"
                    + (String(input, "reason") is { Length: > 0 } why ? $"\nIts reason: {why}" : string.Empty);
            default:
                string json = JsonSerializer.Serialize(input, Indented);
                return input.TryGetProperty("filePath", out var p) && p.ValueKind == JsonValueKind.String
                    ? Where(p.GetString()!, workingFolder) + "\n\n" + json
                    : json;
        }
    }

    /// <summary>
    /// <paramref name="text"/> cut to about <paramref name="max"/> characters for a box that doesn't scroll: the start and the end are kept, with what was left out
    /// said in between, because the part of a long command or file that matters is as often at the end.
    /// </summary>
    public static string Fit(string text, int max = 3000)
    {
        if (text.Length <= max)
        {
            return text;
        }

        int half = max / 2;
        return $"{text[..half]}\n… {text.Length - (2 * half)} characters not shown …\n{text[^half..]}";
    }

    private static string? WhereOrNull(string path, string workingFolder)
    {
        try
        {
            string full = ToolPaths.Resolve(path, workingFolder);
            return $"{full} ({(ToolPaths.IsInside(full, workingFolder) ? "inside" : "OUTSIDE")} the working folder)";
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    /// <summary>The path on its own line, and whether it is inside the working folder.</summary>
    private static string Where(string path, string workingFolder)
    {
        string full = ToolPaths.Resolve(path, workingFolder);
        return $"{full}\n({(ToolPaths.IsInside(full, workingFolder) ? "inside" : "OUTSIDE")} the working folder)";
    }

    /// <summary>The first <see cref="PreviewLines"/> lines as they are, then how many more there are.</summary>
    private static string Preview(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n');
        if (lines.Length <= PreviewLines)
        {
            return string.Join('\n', lines);
        }

        return string.Join('\n', lines.Take(PreviewLines)) + $"\n… {lines.Length - PreviewLines} more lines";
    }

    private static string? String(JsonElement input, string name) =>
        input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
