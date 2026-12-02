namespace KitsuneCode.Core.Config;

/// <summary>What happens when a reply reaches the model's <c>maxOutputTokens</c>: stop (default) or ask the model to carry on.</summary>
public sealed class OutputLimitConfig
{
    public const string DefaultMessage = "Output limit reached. Carry on directly and break the work into smaller pieces.";

    public OutputLimitAction Action { get; set; } = OutputLimitAction.Stop;
    public string Message { get; set; } = DefaultMessage;

    /// <summary>Automatic retries in a row; a real user message resets the count.</summary>
    public int MaxRetries { get; set; } = 2;
}
