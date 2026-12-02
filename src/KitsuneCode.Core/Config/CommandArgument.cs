using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

public sealed class CommandArgument
{
    /// <summary>One of <c>path</c>, <c>shell</c>, <c>string</c> and <c>number</c>; a missing or other value makes the command malformed.</summary>
    public string? Type { get; set; }
    public string Description { get; set; } = string.Empty;

    /// <summary>The value used when the model gives none; an argument without one is required.</summary>
    public JsonElement? Default { get; set; }

    /// <summary>The symbol a <c>string</c> or <c>number</c> is wrapped in.</summary>
    public string? Quote { get; set; }

    /// <summary>The text put in front of the quote symbol wherever it appears in the value.</summary>
    public string? Escape { get; set; }

    [JsonIgnore]
    public ArgumentKind? Kind => Type switch
    {
        "path" => ArgumentKind.Path,
        "shell" => ArgumentKind.Shell,
        "string" => ArgumentKind.String,
        "number" => ArgumentKind.Number,
        _ => null,
    };
}
