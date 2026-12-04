using KitsuneCode.Cli.Ui;
using Terminal.Gui.Drawing;

namespace KitsuneCode.Tests.Ui;

public class MarkdownRendererTests
{
    private const string Example = """
        # Heading One

        ## Heading Two

        Here is some **lorem ipsum** with markdown formatting:

        > Lorem ipsum dolor sit amet, consectetur adipiscing elit.

        - First list item
        - Second list item
          - Nested item

        1. Numbered one
        2. Numbered two

        Some `inline code`, and a block:

        ```lua
        print("Hello from the Kitsune Lua engine!")
        ```

        A [link](https://example.com), a horizontal rule:

        ---

        | Column A | Column B |
        |----------|----------|
        | Alpha    | 1        |
        | Beta     | 2        |

        The end.
        """;

    [Fact]
    public void A_link_reference_definition_does_not_break_the_spans_of_the_text_after_it()
    {
        var lines = MarkdownRenderer.Render("[ref]: https://example.com\n\nsee **bold** text", 60);
        Assert.Contains(lines, l => l.Text.TrimEnd() == "see bold text");
    }

    [Fact]
    public void A_link_reference_definition_after_the_text_does_not_throw_and_is_not_shown()
    {
        var rows = Text("# Answer\n\nKitsune is a fox [1].\n\n[1]: https://example.com/fox");

        Assert.Contains("Answer", rows);
        Assert.Contains("Kitsune is a fox 1.", rows);
        Assert.DoesNotContain(rows, r => r.Contains("example.com"));
    }

    [Fact]
    public void Markup_the_parser_refuses_is_shown_as_plain_text_instead_of_throwing()
    {
        string deep = new string('>', 200) + " deep";

        var rows = Text(deep, 60);

        Assert.Contains(rows, r => r.Contains(">>>>"));
        Assert.Contains(rows, r => r.Contains("deep"));
    }

    [Fact]
    public void A_blank_line_in_a_code_block_is_one_row()
    {
        var rows = Text("```\na\n\nb\n```");

        Assert.Equal(["a", string.Empty, "b"], rows.Select(r => r.TrimEnd()).ToList());
    }

    [Fact]
    public void An_unclosed_fence_in_a_list_item_shows_only_its_own_text_once()
    {
        var rows = Text("- item\n  ```\n  code\n\nafter the list");

        Assert.Equal(1, rows.Count(r => r.Contains("after the list")));
        Assert.Equal(1, rows.Count(r => r.Contains("code")));
    }

    [Theory]
    [InlineData("- item\n  ```\n\tcode")]
    [InlineData("> ```\n> \tcode")]
    [InlineData("- item\n  ```\n  a\n\tb")]
    public void A_tab_indented_last_line_of_an_unclosed_fence_inside_a_container_is_shown(string markdown)
    {
        var rows = Text(markdown);

        Assert.Contains(rows, r => r.Contains("code") || r.Contains('b'));
    }

    [Fact]
    public void Html_entities_render_as_the_characters_they_stand_for()
    {
        Assert.Equal(["AT&T <b> \"q\" é"], Text("AT&amp;T &lt;b&gt; &quot;q&quot; &eacute;"));
    }

    [Fact]
    public void The_example_answer_renders_every_element_without_markup()
    {
        var rows = Text(Example);

        Assert.Contains("Heading One", rows);
        Assert.Contains("Heading Two", rows);
        Assert.Contains("Here is some lorem ipsum with markdown formatting:", rows);
        Assert.Contains("│ Lorem ipsum dolor sit amet, consectetur adipiscing elit.", rows);
        Assert.Contains("• First list item", rows);
        Assert.Contains("• Second list item", rows);
        Assert.Contains("  • Nested item", rows);
        Assert.Contains("1. Numbered one", rows);
        Assert.Contains("2. Numbered two", rows);
        Assert.Contains("Some inline code, and a block:", rows);
        Assert.Contains("A link, a horizontal rule:", rows);
        Assert.Contains(new string('─', 60), rows);
        Assert.Contains("┌──────────┬──────────┐", rows);
        Assert.Contains("│ Column A │ Column B │", rows);
        Assert.Contains("│ Alpha    │ 1        │", rows);
        Assert.Contains("└──────────┴──────────┘", rows);
        Assert.DoesNotContain(rows, r => r.Contains('#') || r.Contains("**") || r.Contains('`') || r.Contains("](") || r.StartsWith("```"));
    }

    [Fact]
    public void Styles_mark_headings_emphasis_code_and_links()
    {
        var lines = MarkdownRenderer.Render(Example, 60);
        var heading = lines.First(l => l.Text == "Heading One");
        var bold = lines.First(l => l.Text.StartsWith("Here is some lorem"));
        var code = lines.First(l => l.Text.StartsWith("Some inline code"));
        var link = lines.First(l => l.Text.StartsWith("A link"));

        Assert.True(StyleAt(heading, 0).HasFlag(TextStyle.Bold));
        Assert.True(StyleAt(bold, 14).HasFlag(TextStyle.Bold));
        Assert.False(StyleAt(bold, 0).HasFlag(TextStyle.Bold));
        Assert.NotEqual(Color.Black, code.Spans.First(s => s.Start == 5).Attr.Background);
        Assert.True(StyleAt(link, 2).HasFlag(TextStyle.Underline));
        Assert.Equal("Lorem ipsum dolor sit amet, consectetur adipiscing elit.".Length + 2, lines.First(l => l.Text.StartsWith("│ Lorem")).Text.Length);
    }

    [Fact]
    public void A_code_block_is_shaded_the_full_width_with_its_language_as_a_label()
    {
        var lines = MarkdownRenderer.Render(Example, 60);
        int label = lines.FindIndex(l => l.Text == "lua");

        Assert.True(label >= 0);
        Assert.Equal("print(\"Hello from the Kitsune Lua engine!\")", lines[label + 1].Text);
        Assert.NotNull(lines[label].Fill);
        Assert.NotNull(lines[label + 1].Fill);
        Assert.True(lines[label + 1].Spans.Count > 1, "the code is highlighted in more than one colour");
    }

    [Fact]
    public void Long_lines_wrap_at_the_width_and_a_wide_table_wraps_its_cells()
    {
        var wrapped = Text("one two three four five six seven eight nine ten", 20);
        Assert.All(wrapped, r => Assert.True(r.Length <= 20));
        Assert.Equal("one two three four five six seven eight nine ten", string.Join(" ", wrapped));

        var table = Text("| Name | Description |\n|---|---|\n| a | a rather long description that cannot fit in one line |", 30);
        Assert.All(table, r => Assert.True(r.Length <= 30, r));
        Assert.True(table.Count(r => r.StartsWith('│')) > 3, "the long cell wraps over several rows");
    }

    [Theory]
    [InlineData("Intro\n\n```lua\nprint(1)")]
    [InlineData("| a | b |")]
    [InlineData("| a | b |\n|---|")]
    [InlineData("| a | b |\n|---|---|\n| 1")]
    [InlineData("half **bold and `code")]
    [InlineData("> quote\n> - item\n>   ```\n>   code")]
    [InlineData("")]
    public void Half_streamed_text_renders_without_errors(string partial) => Assert.NotNull(MarkdownRenderer.Render(partial, 40));

    [Fact]
    public void An_open_fence_and_a_half_table_stay_plain_until_they_close()
    {
        var open = Text("```lua\nprint(1)");
        Assert.Equal(["```lua", "print(1)"], open);
        Assert.DoesNotContain(MarkdownRenderer.Render("```lua\nprint(1)", 40), l => l.Fill is not null);

        Assert.Equal(["| a | b |"], Text("| a | b |"));
        Assert.Equal(["half **bold"], Text("half **bold"));
    }

    [Fact]
    public void Wide_characters_count_as_the_two_columns_they_take()
    {
        string wide = new('漢', 25);

        var paragraph = Text(wide, 20);
        var code = Text($"```\n{wide}\n```", 20);
        var table = Text($"| 名前 | Description |\n|---|---|\n| 漢字 | plain |\n| ab | 😀 smile |", 40);
        var plain = TranscriptView.Wrap($"{wide} and 😀😀😀😀😀😀😀😀😀😀😀😀 words", 20).ToList();

        Assert.Equal([10, 10, 5], paragraph.Select(r => r.Length));
        Assert.Equal([10, 10, 5], code.Select(r => r.Length));
        Assert.Single(table.Select(r => ScreenColumns.Of(r)).Distinct());
        Assert.All(plain, r => Assert.True(ScreenColumns.Of(r) <= 20, r));
        Assert.Equal($"{wide}and😀😀😀😀😀😀😀😀😀😀😀😀words", string.Concat(plain).Replace(" ", string.Empty));
    }

    [Theory]
    [InlineData("abc", 2, 2)]
    [InlineData("漢字", 3, 1)]
    [InlineData("a😀b", 2, 1)]
    [InlineData("a😀b", 3, 3)]
    [InlineData("éx", 1, 2)]
    [InlineData("abc", 0, 0)]
    public void Only_whole_characters_that_fit_are_taken(string text, int columns, int chars) =>
        Assert.Equal(chars, ScreenColumns.Fitting(text, columns));

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(40)]
    public void An_answer_laid_out_as_it_grows_has_the_rows_of_the_whole_text_at_every_step(int step)
    {
        string text = Example
            + "\n\n    indented code\n    more of it\n\n- a\n\n  still a\n\n- b\n\n> quoted\n> on\n\nSetext\n======\n\ntail\r\nwith a carriage return\n\n"
            + "A [ref] link.\n\n[ref]: https://example.com\n\nthe end";
        var grown = new MarkdownRenderer.Streamed();
        var body = new System.Text.StringBuilder();
        for (int at = 0; at < text.Length; at += step)
        {
            body.Append(text.AsSpan(at, Math.Min(step, text.Length - at)));

            Assert.Equal(Shape(MarkdownRenderer.Render(body.ToString(), 60)), Shape(grown.Render(body, 60)));
        }
    }

    [Fact]
    public void A_change_lays_out_its_own_block_and_leaves_the_others_as_they_are()
    {
        var view = new TranscriptView();
        var first = new Block(BlockKind.Answer);
        var second = new Block(BlockKind.Answer);
        first.Body.Append("one");
        second.Body.Append("two");
        view.Blocks.Add(first);
        view.Blocks.Add(second);

        view.Changed();
        view.Changed();
        Assert.Equal(2, view.LaidOut);

        second.Body.Append(" more");
        view.Changed();

        Assert.Equal(3, view.LaidOut);
        Assert.Equal(["one", string.Empty, "two more", string.Empty], view.Rows);
    }

    /// <summary>Rows as text with their styled runs, to compare two layouts.</summary>
    private static List<string> Shape(List<StyledLine> lines) =>
        [.. lines.Select(l => $"{l.Text}|{string.Join(',', l.Spans.Select(s => $"{s.Start}+{s.Length}:{s.Attr}"))}|{l.Fill}")];

    private static List<string> Text(string markdown, int width = 60) => [.. MarkdownRenderer.Render(markdown, width).Select(l => l.Text)];

    private static TextStyle StyleAt(StyledLine line, int column) => line.Spans.First(s => column >= s.Start && column < s.Start + s.Length).Attr.Style;
}
