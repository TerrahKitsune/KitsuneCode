using System.Text;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Terminal.Gui.Drawing;
using TextMateSharp.Grammars;
using Attribute = Terminal.Gui.Drawing.Attribute;
using MdBlock = Markdig.Syntax.Block;

namespace KitsuneCode.Cli.Ui;

/// <summary>A run of one style inside a <see cref="StyledLine"/>.</summary>
internal readonly record struct Span(int Start, int Length, Attribute Attr);

/// <summary>
/// Lays a markdown answer out as styled rows of a given width. Markdig parses; the blocks are laid out here so the
/// rows go into the transcript like any other text (drag-select and copy work on the displayed characters).
/// Unfinished markup, such as a code fence that hasn't closed, is shown as plain text.
/// </summary>
internal static partial class MarkdownRenderer
{
    public static readonly Attribute Plain = new(Color.White, Color.Black);
    private const int BlockCacheChars = 4_000_000;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().Build();
    private static readonly TextMateSyntaxHighlighter Highlighter = new(ThemeName.DarkPlus);
    private static readonly object HighlighterLock = new();
    private static readonly Attribute Dim = new(new Color(140, 140, 140), Color.Black);
    private static readonly Attribute Accent = new(new Color(200, 180, 120), Color.Black);
    private static readonly Color CodeBackground = new(45, 45, 45);
    private static readonly Attribute CodeBase = new(new Color(212, 212, 212), CodeBackground);
    private static readonly Attribute InlineCode = new(new Color(230, 160, 130), new Color(60, 60, 60));
    private static readonly Attribute Link = new(new Color(110, 170, 255), Color.Black, TextStyle.Underline);
    private static readonly Attribute Border = new(new Color(120, 120, 120), Color.Black);

    /// <summary>Rows of finished top-level blocks by width and source, so a streaming answer only lays out its newest block again.</summary>
    private static readonly Dictionary<(int Width, string Source), List<Row>> BlockCache = [];
    private static int _blockCacheChars;

    [Flags]
    private enum Ink
    {
        None = 0,
        Bold = 1,
        Italic = 2,
        Strike = 4,
        Code = 8,
        Link = 16
    }

    /// <summary>The answer as rows. Markup the parser or the layout can't take (a nesting limit, an odd span) is shown as plain wrapped text: a transcript is never lost to it.</summary>
    public static List<StyledLine> Render(string markdown, int width)
    {
        width = Math.Max(8, width);
        string text = markdown.Replace("\r", string.Empty);
        try
        {
            return LayOut(text, width);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            return [.. WrapCells(Text(text, Plain), width).Select(ToLine)];
        }
    }

    private static List<StyledLine> LayOut(string text, int width)
    {
        var document = Markdig.Markdown.Parse(text, Pipeline);
        var rows = new List<Row>();
        for (int i = 0; i < document.Count; i++)
        {
            // The definitions of links are not shown, only what they link.
            if (document[i] is LinkReferenceDefinitionGroup)
            {
                continue;
            }

            if (rows.Count > 0)
            {
                rows.Add(new Row([]));
            }

            rows.AddRange(BlockRowsCached(document, i, text, width));
        }
        return [.. rows.Select(ToLine)];
    }

    /// <summary>The last block may still be growing, so it is always laid out; earlier ones are cached by their source.</summary>
    private static List<Row> BlockRowsCached(MarkdownDocument document, int index, string text, int width)
    {
        var block = document[index];
        if (index == document.Count - 1 || document[index + 1] is LinkReferenceDefinitionGroup)
        {
            return BlockRows(block, text, width, Plain);
        }

        string source = text[block.Span.Start..Math.Min(text.Length, block.Span.End + 1)];
        lock (BlockCache)
        {
            if (BlockCache.TryGetValue((width, source), out var hit))
            {
                return hit;
            }
        }

        var rows = BlockRows(block, text, width, Plain);
        lock (BlockCache)
        {
            if (_blockCacheChars > BlockCacheChars)
            {
                BlockCache.Clear();
                _blockCacheChars = 0;
            }
            if (BlockCache.TryAdd((width, source), rows))
            {
                _blockCacheChars += source.Length;
            }
        }
        return rows;
    }

    private static StyledLine ToLine(Row row)
    {
        var spans = new List<Span>();
        for (int i = 0; i < row.Cells.Count;)
        {
            int j = i;
            while (j < row.Cells.Count && row.Cells[j].Attr == row.Cells[i].Attr)
            {
                j++;
            }

            spans.Add(new Span(i, j - i, row.Cells[i].Attr));
            i = j;
        }
        return new StyledLine(new string([.. row.Cells.Select(c => c.Char)]), spans, row.Fill);
    }

    // ---- blocks
    private static List<Row> Blocks(ContainerBlock container, string source, int width, Attribute attr, bool tight)
    {
        var rows = new List<Row>();
        foreach (var block in container)
        {
            if (rows.Count > 0 && !tight)
            {
                rows.Add(new Row([]));
            }

            rows.AddRange(BlockRows(block, source, width, attr));
        }
        return rows;
    }

    private static List<Row> BlockRows(MdBlock block, string source, int width, Attribute attr)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var headingInk = new Attribute(heading.Level == 1 ? new Color(255, 215, 130) : new Color(200, 180, 120), Color.Black, TextStyle.Bold);
                return WrapCells(Inlines(heading.Inline, headingInk), width);
            case ParagraphBlock paragraph:
                return WrapCells(Inlines(paragraph.Inline, attr), width);
            case ListBlock list:
                return ListRows(list, source, width, attr);
            case QuoteBlock quote:
                var quoted = Blocks(quote, source, Math.Max(4, width - 2), Dim, tight: false);
                return Prefixed(quoted, Text("│ ", Dim), Text("│ ", Dim));
            case ThematicBreakBlock:
                return [new Row(Text(new string('─', width), Dim))];
            case FencedCodeBlock { ClosingFencedCharCount: 0 } open:
                return WrapCells(Text(source[open.Span.Start..OpenFenceEnd(open, source)], attr), width);
            case CodeBlock code:
                return CodeRows(code, width);
            case Table table:
                return TableRows(table, width, attr);
            case LeafBlock leaf:
                return WrapCells(Text(source.Substring(leaf.Span.Start, Math.Min(leaf.Span.Length, source.Length - leaf.Span.Start)), attr), width);
            case ContainerBlock container:
                return Blocks(container, source, width, attr, tight: false);
            default:
                return [];
        }
    }

    /// <summary>Where an unclosed fence's own text ends: its last line of code, or the end of its opening line. (The block's span doesn't say.)</summary>
    private static int OpenFenceEnd(FencedCodeBlock open, string source)
    {
        int end;
        if (open.Lines.Count > 0)
        {
            end = Math.Min(source.Length, open.Lines.Lines[open.Lines.Count - 1].Slice.End + 1);
        }
        else
        {
            int newline = source.IndexOf('\n', open.Span.Start);
            end = newline < 0 ? source.Length : newline;
        }

        // Inside a list or quote a tab-indented line is not recorded as a line of the fence, though it belongs to it: the container knows where its content stops.
        if (open.Parent is { } parent and not MarkdownDocument)
        {
            int next = parent.IndexOf(open) + 1;
            int containerEnd = next < parent.Count ? parent[next].Span.Start : Math.Min(source.Length, parent.Span.End + 1);
            end = Math.Max(end, containerEnd);
        }
        return end;
    }

    private static List<Row> ListRows(ListBlock list, string source, int width, Attribute attr)
    {
        var rows = new List<Row>();
        int number = int.TryParse(list.OrderedStart, out int start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            string marker = list.IsOrdered ? $"{number++}{list.OrderedDelimiter}" + " " : "• ";
            var inner = Blocks(item, source, Math.Max(4, width - marker.Length), attr, tight: true);
            rows.AddRange(Prefixed(inner, Text(marker, Accent), Text(new string(' ', marker.Length), attr)));
        }
        return rows;
    }

    private static List<Row> Prefixed(List<Row> rows, List<Cell> first, List<Cell> rest)
    {
        if (rows.Count == 0)
        {
            rows.Add(new Row([]));
        }

        return [.. rows.Select((r, i) => r with { Cells = [.. i == 0 ? first : rest, .. r.Cells] })];
    }

    private static List<Row> CodeRows(CodeBlock code, int width)
    {
        var rows = new List<Row>();
        string language = (code as FencedCodeBlock)?.Info?.Trim() ?? string.Empty;
        var label = new Attribute(Dim.Foreground, CodeBackground);
        if (language.Length > 0)
        {
            rows.Add(new Row(Text(language, label), CodeBase));
        }

        lock (HighlighterLock)
        {
            Highlighter.ResetState();
            foreach (var line in code.Lines.Lines.Take(code.Lines.Count).Select(l => l.ToString().Replace("\t", "    ")))
            {
                var cells = new List<Cell>();
                try
                {
                    foreach (var segment in Highlighter.Highlight(line, language))
                    {
                        cells.AddRange(Text(segment.Text, CodeAttribute(segment.Role)));
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException)
                {
                    cells = Text(line, CodeBase);
                }
                int start = 0;
                do
                {
                    int taken = Fitting(cells, start, width);
                    rows.Add(new Row(cells.GetRange(start, taken), CodeBase));
                    start += taken;
                }
                while (start < cells.Count);
            }
        }
        return rows;
    }

    private static Attribute CodeAttribute(VisualRole? role) => new(
        role switch
        {
            VisualRole.CodeKeyword or VisualRole.CodePreprocessor => new Color(86, 156, 214),
            VisualRole.CodeString => new Color(206, 145, 120),
            VisualRole.CodeComment => new Color(106, 153, 85),
            VisualRole.CodeNumber or VisualRole.CodeConstant => new Color(181, 206, 168),
            VisualRole.CodeType or VisualRole.CodeAttribute => new Color(78, 201, 176),
            VisualRole.CodeFunctionName => new Color(220, 220, 170),
            _ => CodeBase.Foreground,
        },
        CodeBackground);

    // ---- tables
    private static List<Row> TableRows(Table table, int width, Attribute attr)
    {
        var grid = table.OfType<TableRow>().Select(r => (r.IsHeader, Cells: r.OfType<TableCell>().Select(c => CellContent(c, r.IsHeader ? new Attribute(attr.Foreground, attr.Background, TextStyle.Bold) : attr)).ToList())).ToList();
        int columns = grid.Max(r => r.Cells.Count);
        if (columns == 0)
        {
            return [];
        }

        var natural = new int[columns];
        foreach (var row in grid)
        {
            for (int c = 0; c < row.Cells.Count; c++)
            {
                natural[c] = Math.Max(natural[c], row.Cells[c].SplitLines().Max(Columns));
            }
        }

        var widths = FitColumns(natural, width - ((3 * columns) + 1));

        var rows = new List<Row>();
        Row Rule(char left, char middle, char right) =>
            new(Text(left + string.Join(middle, widths.Select(w => new string('─', w + 2))) + right, Border));

        rows.Add(Rule('┌', '┬', '┐'));
        for (int r = 0; r < grid.Count; r++)
        {
            var wrapped = Enumerable.Range(0, columns).Select(c => c < grid[r].Cells.Count ? WrapCells(grid[r].Cells[c], widths[c]) : [new Row([])]).ToList();
            for (int line = 0; line < wrapped.Max(w => w.Count); line++)
            {
                var cells = Text("│", Border);
                for (int c = 0; c < columns; c++)
                {
                    var content = line < wrapped[c].Count ? wrapped[c][line].Cells : [];
                    cells.AddRange(Text(" ", attr));
                    cells.AddRange(content);
                    cells.AddRange(Text(new string(' ', Math.Max(0, widths[c] - Columns(content)) + 1), attr));
                    cells.AddRange(Text("│", Border));
                }
                rows.Add(new Row(cells));
            }
            if (grid[r].IsHeader && r < grid.Count - 1)
            {
                rows.Add(Rule('├', '┼', '┤'));
            }
        }
        rows.Add(Rule('└', '┴', '┘'));
        return rows;
    }

    private static List<Cell> CellContent(TableCell cell, Attribute attr)
    {
        var content = new List<Cell>();
        foreach (var paragraph in cell.OfType<ParagraphBlock>())
        {
            if (content.Count > 0)
            {
                content.Add(new Cell('\n', attr, 0));
            }

            content.AddRange(Inlines(paragraph.Inline, attr));
        }
        return content;
    }

    /// <summary>Column widths that fit <paramref name="available"/>: natural widths when they fit, else shrunk in proportion.</summary>
    private static int[] FitColumns(int[] natural, int available)
    {
        available = Math.Max(natural.Length, available);
        if (natural.Sum() <= available)
        {
            return natural;
        }

        const int Floor = 6;
        var widths = natural.Select(n => Math.Min(n, Floor)).ToArray();
        int spare = available - widths.Sum();
        if (spare < 0)
        {
            return [.. natural.Select(_ => Math.Max(1, available / natural.Length))];
        }

        var extra = natural.Select((n, i) => n - widths[i]).ToArray();
        int wanted = extra.Sum();
        for (int i = 0; i < widths.Length && wanted > 0; i++)
        {
            widths[i] += (int)((long)extra[i] * spare / wanted);
        }

        for (int i = 0; widths.Sum() < available; i = (i + 1) % widths.Length)
        {
            if (widths[i] < natural[i])
            {
                widths[i]++;
            }
        }

        return widths;
    }

    // ---- inlines and wrapping
    private static List<Cell> Text(string text, Attribute attr)
    {
        var cells = new List<Cell>(text.Length);
        for (int i = 0; i < text.Length;)
        {
            // A character outside the basic plane is two chars: the first carries its width.
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int chars);
            cells.Add(new Cell(text[i], attr, ScreenColumns.Of(rune)));
            for (int rest = 1; rest < chars; rest++)
            {
                cells.Add(new Cell(text[i + rest], attr, 0));
            }

            i += chars;
        }

        return cells;
    }

    private static int Columns(List<Cell> cells) => cells.Sum(c => c.Width);

    /// <summary>How many cells from <paramref name="start"/> fit in <paramref name="width"/> columns: at least one, and one that takes no room stays with the one before it.</summary>
    private static int Fitting(List<Cell> cells, int start, int width)
    {
        int used = 0;
        int end = start;
        while (end < cells.Count && (end == start || cells[end].Width == 0 || used + cells[end].Width <= width))
        {
            used += cells[end].Width;
            end++;
        }

        return end - start;
    }

    private static List<Cell> Inlines(ContainerInline? container, Attribute attr)
    {
        var cells = new List<Cell>();
        if (container is not null)
        {
            Walk(container, attr, Ink.None, cells);
        }

        return cells;
    }

    private static Attribute Styled(Attribute attr, Ink ink)
    {
        if (ink.HasFlag(Ink.Code))
        {
            return InlineCode;
        }

        var style = attr.Style;
        if (ink.HasFlag(Ink.Bold))
        {
            style |= TextStyle.Bold;
        }

        if (ink.HasFlag(Ink.Italic))
        {
            style |= TextStyle.Italic;
        }

        if (ink.HasFlag(Ink.Strike))
        {
            style |= TextStyle.Strikethrough;
        }

        return ink.HasFlag(Ink.Link) ? new Attribute(Link.Foreground, attr.Background, style | TextStyle.Underline) : new Attribute(attr.Foreground, attr.Background, style);
    }

    private static void Walk(ContainerInline container, Attribute attr, Ink ink, List<Cell> cells)
    {
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    cells.AddRange(Text(literal.Content.ToString(), Styled(attr, ink)));
                    break;
                case CodeInline code:
                    cells.AddRange(Text(code.Content, Styled(attr, ink | Ink.Code)));
                    break;
                case LineBreakInline:
                    cells.Add(new Cell('\n', attr, 0));
                    break;
                case EmphasisInline emphasis:
                    var added = emphasis.DelimiterChar == '~' && emphasis.DelimiterCount == 2 ? Ink.Strike : emphasis.DelimiterChar is '*' or '_' ? (emphasis.DelimiterCount >= 2 ? Ink.Bold : Ink.Italic) : Ink.None;
                    Walk(emphasis, attr, ink | added, cells);
                    break;
                case LinkInline link:
                    Walk(link, attr, ink | (link.IsImage ? Ink.Italic : Ink.Link), cells);
                    break;
                case AutolinkInline auto:
                    cells.AddRange(Text(auto.Url, Styled(attr, ink | Ink.Link)));
                    break;
                case HtmlEntityInline entity:
                    cells.AddRange(Text(entity.Transcoded.ToString(), Styled(attr, ink)));
                    break;
                case HtmlInline html:
                    cells.AddRange(Text(html.Tag, Styled(attr, ink)));
                    break;
                case DelimiterInline delimiter:
                    cells.AddRange(Text(delimiter.ToLiteral(), Styled(attr, ink)));
                    break;
                case ContainerInline nested:
                    Walk(nested, attr, ink, cells);
                    break;
            }
        }
    }

    private static List<Row> WrapCells(List<Cell> cells, int width)
    {
        var rows = new List<Row>();
        foreach (var line in cells.SplitLines())
        {
            var rest = line;
            if (rest.Count == 0)
            {
                rows.Add(new Row([]));
                continue;
            }
            while (Fitting(rest, 0, width) is var fits && fits < rest.Count)
            {
                int cut = rest.FindLastIndex(fits, c => c.Char == ' ');
                if (cut <= 0)
                {
                    cut = fits;
                }

                rows.Add(new Row(rest.Take(cut).ToList()));
                rest = [.. rest.Skip(cut).SkipWhile(c => c.Char == ' ')];
            }
            rows.Add(new Row(rest));
        }
        return rows;
    }

    private static IEnumerable<List<Cell>> SplitLines(this List<Cell> cells)
    {
        var line = new List<Cell>();
        foreach (var cell in cells)
        {
            if (cell.Char == '\n')
            {
                yield return line;
                line = [];
            }
            else
            {
                line.Add(cell);
            }
        }
        yield return line;
    }

    private readonly record struct Cell(char Char, Attribute Attr, int Width);

    private readonly record struct Row(List<Cell> Cells, Attribute? Fill = null);
}
