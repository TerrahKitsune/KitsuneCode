using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>A tool argument was missing or of the wrong type; the message goes back to the model.</summary>
public sealed class ToolArgumentException(string message) : Exception(message);

static class ToolArgs
{
    public static string String(JsonElement input, string name) =>
        OptionalString(input, name) ?? throw new ToolArgumentException($"The required parameter '{name}' is missing.");

    public static string? OptionalString(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ToolArgumentException($"The parameter '{name}' must be a string.");
    }

    public static int? OptionalInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)) return number;
        throw new ToolArgumentException($"The parameter '{name}' must be a whole number.");
    }

    public static bool OptionalBool(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool b) => b,
            _ => throw new ToolArgumentException($"The parameter '{name}' must be true or false."),
        };
    }

    public static List<string> OptionalStrings(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array) throw new ToolArgumentException($"The parameter '{name}' must be a list of strings.");
        return [.. value.EnumerateArray().Select(v => v.GetString() ?? "")];
    }

    public static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

/// <summary>Remembers which files the model has read this session, so write and edit can insist on it.</summary>
public sealed class FileReadTracker
{
    readonly Dictionary<string, DateTime> _read = new(StringComparer.OrdinalIgnoreCase);

    public void MarkRead(string path)
    {
        lock (_read) _read[path] = File.GetLastWriteTimeUtc(path);
    }

    /// <summary>Null when the file may be changed; otherwise why not.</summary>
    public string? CheckCanChange(string path)
    {
        if (!File.Exists(path)) return null;
        lock (_read)
        {
            if (!_read.TryGetValue(path, out var seen))
                return $"You must read {path} with the read tool before changing it.";
            if (File.GetLastWriteTimeUtc(path) != seen)
                return $"{path} has changed since it was last read. Read it again before changing it.";
        }
        return null;
    }
}
