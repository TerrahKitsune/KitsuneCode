using KitsuneCode.Cli.Ui;

namespace KitsuneCode.Tests.Ui;

/// <summary>How the add-server dialog reads a command line.</summary>
public class McpDialogsTests
{
    [Theory]
    [InlineData("kitsune --mcp", new[] { "kitsune", "--mcp" })]
    [InlineData("  npx   -y  pkg  ", new[] { "npx", "-y", "pkg" })]
    [InlineData("\"C:\\Program Files\\k\\k.exe\" 'a b' c\"d e\"f", new[] { "C:\\Program Files\\k\\k.exe", "a b", "cd ef" })]
    [InlineData("tool \"\"", new[] { "tool", "" })]
    [InlineData("", new string[0])]
    public void A_command_line_splits_on_spaces_outside_quotes_and_keeps_backslashes(string line, string[] words) =>
        Assert.Equal(words, McpDialogs.SplitCommandLine(line));
}
