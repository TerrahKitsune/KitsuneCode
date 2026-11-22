using System.Text;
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

/// <summary>Reads and writes text files in the encoding they already have.</summary>
static class TextFile
{
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The text and encoding of a file: a byte order mark decides (UTF-8, UTF-16 or UTF-32); without one the file
    /// must be valid UTF-8. Null when it isn't, so a caller never rewrites, say, a Windows-1252 file as UTF-8.
    /// </summary>
    public static (string Text, Encoding Encoding)? Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        foreach (var encoding in new Encoding[] { new UTF32Encoding(false, true), new UTF32Encoding(true, true), new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
        {
            var preamble = encoding.GetPreamble();
            if (bytes.AsSpan().StartsWith(preamble)) return (encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), encoding);
        }
        try { return (StrictUtf8.GetString(bytes), new UTF8Encoding(false)); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>The encoding to keep when replacing a file: its own when it can be read, else UTF-8 without a BOM.</summary>
    public static Encoding EncodingOf(string path) =>
        File.Exists(path) && Read(path) is { } existing ? existing.Encoding : new UTF8Encoding(false);
}
