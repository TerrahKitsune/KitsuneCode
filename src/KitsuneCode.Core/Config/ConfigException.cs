namespace KitsuneCode.Core.Config;

/// <summary>A config problem, naming the file and, when known, the field.</summary>
public sealed class ConfigException(string file, string? field, string problem)
    : Exception(field is null ? $"{file}: {problem}" : $"{file}: {field}: {problem}")
{
    public string File { get; } = file;
}
