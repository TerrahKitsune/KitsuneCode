namespace KitsuneCode.Core.Config;

/// <summary>The shape of a provider file: how to reach the provider, and its models by key (without a <c>provider</c>: the file is the provider).</summary>
public sealed class ProviderFileShape
{
    public ProviderConfig Connection { get; set; } = new();

    /// <summary>Null when the file has no <c>models</c>, as a <c>single</c> provider's has none.</summary>
    public Dictionary<string, ModelConfig>? Models { get; set; }
}
