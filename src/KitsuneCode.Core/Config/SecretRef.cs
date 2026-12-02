using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Config;

public enum SecretKind
{
    File,
    Env
}

/// <summary>
/// A reference to a secret, <c>{file:path}</c> or <c>{env:NAME}</c>. The reference is what gets stored, shown and
/// logged; the value only exists for the moment <see cref="Resolve"/> hands it to its user.
/// </summary>
[JsonConverter(typeof(SecretRefJsonConverter))]
public sealed partial class SecretRef
{
    private SecretRef(string reference, SecretKind kind, string target)
    {
        Reference = reference;
        Kind = kind;
        Target = target;
    }

    public string Reference { get; }
    public SecretKind Kind { get; }
    public string Target { get; }

    public static bool TryParse(string text, out SecretRef? secret)
    {
        var match = ReferencePattern().Match(text.Trim());
        secret = match.Success
            ? new SecretRef(text.Trim(), match.Groups["file"].Success ? SecretKind.File : SecretKind.Env, match.Groups["file"].Success ? match.Groups["file"].Value : match.Groups["env"].Value)
            : null;
        return secret is not null;
    }

    public static SecretRef Parse(string text) =>
        TryParse(text, out var secret) ? secret! : throw new FormatException("A secret must be a {file:…} or {env:…} reference.");

    /// <summary>Reads the secret now. Errors name the reference, never the value.</summary>
    public string Resolve()
    {
        switch (Kind)
        {
            case SecretKind.File:
                string path = KitsunePaths.Expand(Target);

                // A relative path would be read from wherever kc was started.
                if (!Path.IsPathRooted(path))
                {
                    throw new SecretException($"The path of {Reference} must be absolute, or start with ~ or %USERPROFILE%.");
                }

                if (!File.Exists(path))
                {
                    throw new SecretException($"Secret file not found for {Reference}.");
                }

                try
                {
                    return File.ReadAllText(path).Trim();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new SecretException($"Secret file for {Reference} could not be read ({e.GetType().Name}).");
                }
            default:
                string? value = Environment.GetEnvironmentVariable(Target);
                if (string.IsNullOrEmpty(value))
                {
                    throw new SecretException($"Environment variable for {Reference} is not set.");
                }

                return value;
        }
    }

    public override string ToString() => Reference;

    // A whole value that is one reference. {env:A}:{env:B} and {env:NAME:default} are text with references in it, which EnvReference fills in.
    [GeneratedRegex(@"^\{(?:file:(?<file>[^{}]+)|env:(?<env>[^:{}]+))\}$")]
    private static partial Regex ReferencePattern();
}
