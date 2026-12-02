using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

/// <summary>
/// <c>{env:NAME}</c> and <c>{env:NAME:default}</c> inside a config string (an MCP server's url, command, args and
/// headers): a set, non-empty variable's value is used, else the default; unset with no default is an error naming the variable.
/// <c>{file:path}</c> is the content of a secret file.
/// </summary>
public static partial class EnvReference
{
    public static bool Contains(string text) => text.Contains("{env:", StringComparison.Ordinal);

    /// <summary>The variable names <paramref name="text"/> refers to.</summary>
    public static IEnumerable<string> Names(string text) => Pattern().Matches(text).Where(m => m.Groups[1].Success).Select(m => m.Groups[1].Value);

    /// <summary>The variable name when <paramref name="text"/> is exactly one <c>{env:NAME}</c> or <c>{env:NAME:default}</c>, else null.</summary>
    public static string? WholeName(string text) => Pattern().Match(text) is { Success: true, Length: var length } match && length == text.Length && match.Groups[1].Success ? match.Groups[1].Value : null;

    public static string Expand(string text, Func<string, string?>? lookup = null)
    {
        lookup ??= Environment.GetEnvironmentVariable;
        return Pattern().Replace(text, match =>
        {
            if (match.Groups[3].Success)
            {
                return SecretRef.Parse($"{{file:{match.Groups[3].Value}}}").Resolve();
            }

            string name = match.Groups[1].Value;
            if (lookup(name) is { Length: > 0 } value)
            {
                return value;
            }

            if (match.Groups[2].Success)
            {
                return match.Groups[2].Value;
            }

            throw new SecretException($"Environment variable {name} is not set, and {match.Value} has no default.");
        });
    }

    [GeneratedRegex(@"\{(?:env:([^:{}]+)(?::([^{}]*))?|file:([^{}]+))\}")]
    private static partial Regex Pattern();
}
