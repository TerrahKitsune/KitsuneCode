namespace KitsuneCode.Core.Config;

public sealed class HookConfig
{
    public string? Match { get; set; }
    public string Command { get; set; } = string.Empty;
    public int TimeoutMs { get; set; } = 60000;
}
