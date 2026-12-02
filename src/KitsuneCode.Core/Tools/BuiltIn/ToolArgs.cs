using System.Text.Json;

namespace KitsuneCode.Core.Tools.BuiltIn;

internal static class ToolArgs
{
    public static string String(JsonElement input, string name) =>
        OptionalString(input, name) ?? throw new ToolArgumentException($"The required parameter '{name}' is missing.");

    public static string? OptionalString(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ToolArgumentException($"The parameter '{name}' must be a string.");
    }

    public static int? OptionalInt(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number))
        {
            return number;
        }

        throw new ToolArgumentException($"The parameter '{name}' must be a whole number.");
    }

    public static bool OptionalBool(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var value))
        {
            return false;
        }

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
        {
            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new ToolArgumentException($"The parameter '{name}' must be a list of strings.");
        }

        return [.. value.EnumerateArray().Select(v => v.GetString() ?? string.Empty)];
    }

    public static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
