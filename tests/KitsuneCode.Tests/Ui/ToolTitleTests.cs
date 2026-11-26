using System.Text.Json;
using KitsuneCode.Cli.Ui;

namespace KitsuneCode.Tests.Ui;

/// <summary>The header line of a tool block in the transcript.</summary>
public class ToolTitleTests
{
    [Theory]
    [InlineData("bash", """{"command":"ls -la","description":"Check scratchpad folder"}""", "bash  Check scratchpad folder")]
    [InlineData("bash", """{"command":"ls -la"}""", "bash  ls -la")]
    [InlineData("bash", """{"command":"ls -la","description":" "}""", "bash  ls -la")]
    [InlineData("create_issue", """{"path":"a/b","description":"A long body"}""", "create_issue  a/b")]
    public void A_bash_block_is_headed_by_its_description_when_it_has_one_and_other_tools_by_what_they_act_on(string tool, string input, string title)
    {
        Assert.Equal(title, TranscriptBuilder.ToolTitle(tool, JsonDocument.Parse(input).RootElement));
    }
}
