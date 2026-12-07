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
    [InlineData("review", """{"text":"the login page works","description":"login page"}""", "review  login page")]
    [InlineData("review", """{"text":"the login page works"}""", "review  the login page works")]
    [InlineData("review", """{"text":"the login page works","description":" "}""", "review  the login page works")]
    public void A_block_is_headed_by_what_it_acts_on_a_bash_and_a_review_block_by_their_description_when_they_have_one(string tool, string input, string title)
    {
        Assert.Equal(title, TranscriptBuilder.ToolTitle(tool, JsonDocument.Parse(input).RootElement));
    }
}
