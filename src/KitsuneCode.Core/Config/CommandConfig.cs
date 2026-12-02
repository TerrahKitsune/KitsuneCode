using System.Text.Json;

namespace KitsuneCode.Core.Config;

public enum ArgumentKind
{
    Path,
    Shell,
    String,
    Number
}

/// <summary>
/// A tool of the agent's own: it runs <see cref="Tool"/> with <see cref="Parameters"/>, in which <c>{@name}</c> is where the model's
/// argument of that name goes.
/// </summary>
public sealed class CommandConfig
{
    /// <summary>What the model sees as the tool's description.</summary>
    public string Description { get; set; } = string.Empty;
    public string Tool { get; set; } = string.Empty;
    public Dictionary<string, CommandArgument> Arguments { get; set; } = [];

    /// <summary>The wrapped tool's parameters; a parameter the command does not give keeps the tool's default.</summary>
    public Dictionary<string, JsonElement> Parameters { get; set; } = [];
}
