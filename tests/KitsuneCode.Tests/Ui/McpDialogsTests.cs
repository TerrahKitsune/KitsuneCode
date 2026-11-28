using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Ui;

/// <summary>How the add-server dialog reads a command line, and how a tool is shown in full.</summary>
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

    [Fact]
    public void A_tool_shows_its_whole_description_and_each_parameter_with_type_requirement_and_description()
    {
        var schema = JsonDocument.Parse("""
            { "type": "object", "required": ["path"], "properties": {
                "path": { "type": "string", "description": "The file to read, absolute or relative to the working folder." },
                "limit": { "type": ["integer", "null"] },
                "mode": {} } }
            """).RootElement;
        var tool = new McpReportedTool("read_file", "Reads a file.\nLong files are cut.", schema);

        Assert.Equal(
        [
            "Reads a file.", "Long files are cut.", "",
            "Parameters:",
            "  path  string  required", "      The file to read, absolute or", "      relative to the working folder.",
            "  limit  integer|null  optional",
            "  mode  any  optional",
        ], McpDialogs.ToolText(tool, 40));
    }

    [Fact]
    public void A_tool_without_parameters_or_description_says_so() =>
        Assert.Equal(["(no description)", "", "No parameters."], McpDialogs.ToolText(new McpReportedTool("ping", null, JsonDocument.Parse("""{"type":"object"}""").RootElement), 40));
}
