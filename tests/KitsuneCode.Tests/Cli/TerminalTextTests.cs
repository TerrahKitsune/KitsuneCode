using KitsuneCode.Cli;
using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Cli;

/// <summary>Text from a model or a tool does not reach a terminal as commands to it.</summary>
public class TerminalTextTests
{
    [Fact]
    public void Escape_sequences_and_other_control_characters_are_replaced_and_line_breaks_and_tabs_stay()
    {
        // an OSC 52 clipboard write, a title change, a C1 control and a bell
        string clean = TerminalText.Clean("a\u001b]52;c;ZXZpbA==\u0007b\u001b]0;title\u0007\u009dc\ttab\nline\r\nwindows\r\n");

        Assert.DoesNotContain(clean, c => c < ' ' && c is not ('\n' or '\r' or '\t'));
        Assert.DoesNotContain('\u009d', clean);
        Assert.Equal("a\uFFFD]52;c;ZXZpbA==\uFFFDb\uFFFD]0;title\uFFFD\uFFFDc\ttab\nline\r\nwindows\r\n", clean);
    }

    [Fact]
    public void A_stats_text_with_windows_line_ends_comes_through_a_clean_unchanged()
    {
        string text = $"Session s1{Environment.NewLine}  turns: 2{Environment.NewLine}";

        Assert.Equal(text, TerminalText.Clean(text));
    }

    [Fact]
    public void Plain_text_is_returned_as_it_is()
    {
        string text = "héllo ✓ — plain\ttext\nsecond line";
        Assert.Same(text, TerminalText.Clean(text));
    }

    [Fact]
    public void A_notice_on_stderr_is_cleaned()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        new JsonLinesSink(stdout, stderr).Emit(new Notice("model said \u001b]52;c;ZXZpbA==\u0007"));

        Assert.DoesNotContain('\u001b', stderr.ToString());
        Assert.Contains("model said", stderr.ToString());
    }
}
