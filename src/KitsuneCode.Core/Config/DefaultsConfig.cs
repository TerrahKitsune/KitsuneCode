namespace KitsuneCode.Core.Config;

public sealed class DefaultsConfig
{
    public string Agent { get; set; } = "build";
    public string? Model { get; set; }
    public double CompactAt { get; set; } = 0.85;
}
