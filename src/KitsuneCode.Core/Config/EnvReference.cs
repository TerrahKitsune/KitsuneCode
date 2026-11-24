using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

/// <summary>
/// <c>{env:NAME}</c> and <c>{env:NAME:default}</c> inside a config string (an MCP server's url, command, args and
/// headers): a set, non-empty variable's value is used, else the default; unset with no default is an error naming the variable.
/// </summary>
public static partial class EnvReference
{
    public static bool Contains(string text) => text.Contains("{env:", StringComparison.Ordinal);

    /// <summary>The variable names <paramref name="text"/> refers to.</summary>
    public static IEnumerable<string> Names(string text) => Pattern().Matches(text).Select(m => m.Groups[1].Value);

    public static string Expand(string text, Func<string, string?>? lookup = null)
    {
        lookup ??= Environment.GetEnvironmentVariable;
        return Pattern().Replace(text, match =>
        {
            string name = match.Groups[1].Value;
            if (lookup(name) is { Length: > 0 } value) return value;
            if (match.Groups[2].Success) return match.Groups[2].Value;
            throw new SecretException($"Environment variable {name} is not set, and {match.Value} has no default.");
        });
    }

    [GeneratedRegex(@"\{env:([^:{}]+)(?::([^{}]*))?\}")]
    private static partial Regex Pattern();
}
