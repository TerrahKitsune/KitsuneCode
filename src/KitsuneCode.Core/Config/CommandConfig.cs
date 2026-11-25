using System.Text.Json;
using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>
/// A tool of the agent's own: it runs <see cref="Tool"/> with <see cref="Parameters"/>, in which <c>{@name}</c> is where the model's
/// argument of that name goes.
/// </summary>
public sealed class CommandConfig
{
    /// <summary>What the model sees as the tool's description.</summary>
    public string Description { get; set; } = "";
    public string Tool { get; set; } = "";
    public Dictionary<string, CommandArgument> Arguments { get; set; } = [];
    /// <summary>The wrapped tool's parameters; a parameter the command does not give keeps the tool's default.</summary>
    public Dictionary<string, JsonElement> Parameters { get; set; } = [];
}

public sealed class CommandArgument
{
    /// <summary>One of <c>path</c>, <c>shell</c>, <c>string</c> and <c>number</c>; a missing or other value makes the command malformed.</summary>
    public string? Type { get; set; }
    public string Description { get; set; } = "";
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

public enum ArgumentKind { Path, Shell, String, Number }
