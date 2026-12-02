namespace KitsuneCode.Core.Config;

public sealed class ShellConfig
{
    public ShellKind Kind { get; set; } = ShellKind.Bash;
    public string? Path { get; set; }
}
