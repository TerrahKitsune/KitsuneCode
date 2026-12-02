using System.Text;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// The scrolling transcript. Draws blocks itself so it can do its own drag-select (Terminal.Gui holds the mouse, so
/// the terminal's own selection doesn't work): a drag selects and copies on release, a click on a header toggles
/// the block. Up/Down pick a collapsible block, Enter/Space toggle it.
/// </summary>
internal sealed class TranscriptView : View
{
    private static readonly Attribute UserAttr = new(Color.Black, new Color(120, 170, 255));
    private static readonly Attribute DimAttr = new(new Color(140, 140, 140), Color.Black);
    private static readonly Attribute HeaderAttr = new(new Color(200, 180, 120), Color.Black);
    private static readonly Attribute SelectedAttr = new(Color.Black, new Color(200, 180, 120));
    private static readonly Attribute AnswerAttr = new(Color.White, Color.Black);
    private static readonly Attribute NoticeAttr = new(new Color(150, 200, 255), Color.Black);
    private static readonly Attribute ErrorAttr = new(new Color(255, 110, 110), Color.Black);
    private static readonly Attribute SelectionAttr = new(Color.Black, new Color(170, 170, 170));

    /// <summary>Rendered markdown rows of an answer, kept until its text or the width changes.</summary>
    private readonly Dictionary<Block, (int Length, int Width, List<StyledLine> Lines)> _rendered = [];

    private int _scroll;
    private bool _follow = true;
    private int _selected = -1;
    private List<Line> _lines = [];

    // ---- drag-select, in transcript coordinates (line index, column)
    private (int Line, int Col)? _anchor;

    // ---- drag-select, in transcript coordinates (line index, column)
    private (int Line, int Col)? _caret;
    private bool _dragging;

    public TranscriptView() => CanFocus = true;

    public List<Block> Blocks { get; } = [];

    public Action<string>? Copied { get; set; }

    public bool HasSelection => _anchor is { } a && _caret is { } c && a != c;

    internal IReadOnlyList<string> Rows => [.. _lines.Select(l => l.Text)];

    public void Changed()
    {
        Rebuild();
        SetNeedsDraw();
    }

    public void SetAllExpanded(bool expanded)
    {
        foreach (var b in Blocks.Where(b => b.Collapsible))
        {
            b.Expanded = expanded;
        }

        Changed();
    }

    public void Toggle(Block block)
    {
        block.Expanded = !block.Expanded;
        Changed();
    }

    public void ScrollToStart()
    {
        _follow = false;
        _scroll = 0;
        Changed();
    }

    public void ScrollToEnd()
    {
        _follow = true;
        Changed();
    }

    public void Scroll(int delta)
    {
        int max = Math.Max(0, _lines.Count - Viewport.Height);
        _scroll = Math.Clamp(_scroll + delta, 0, max);
        _follow = _scroll == max;
        SetNeedsDraw();
    }

    public void CopySelection()
    {
        string text = SelectedText();
        if (text.Length > 0)
        {
            Copied?.Invoke(text);
        }
    }

    internal static IEnumerable<string> Wrap(string text, int width)
    {
        foreach (var raw in text.Replace("\r", string.Empty).Replace("\t", "    ").Split('\n'))
        {
            var line = raw;
            if (line.Length == 0)
            {
                yield return string.Empty;
                continue;
            }
            while (line.Length > width)
            {
                int cut = line.LastIndexOf(' ', width);
                if (cut <= 0)
                {
                    cut = width;
                }

                yield return line[..cut];
                line = line[cut..].TrimStart();
            }
            yield return line;
        }
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        Rebuild();
        var collapsibles = Blocks.Where(b => b.Collapsible).ToList();
        Block? selected = HasFocus && _selected >= 0 && _selected < collapsibles.Count ? collapsibles[_selected] : null;
        for (int row = 0; row < Viewport.Height; row++)
        {
            int i = _scroll + row;
            string text = i < _lines.Count ? _lines[i].Text : string.Empty;
            var attr = AnswerAttr;
            Line? current = i < _lines.Count ? _lines[i] : null;
            if (current is { } line)
            {
                var (block, header) = (line.Block, line.Header);
                attr = block.Kind switch
                {
                    BlockKind.User => UserAttr,
                    BlockKind.Notice => NoticeAttr,
                    BlockKind.Error => ErrorAttr,
                    BlockKind.Reasoning or BlockKind.Tool or BlockKind.Compaction => header ? (block == selected ? SelectedAttr : HeaderAttr) : DimAttr,
                    _ => AnswerAttr,
                };
                if (line.Fill is { } fill)
                {
                    attr = fill;
                }
            }
            string padded = text.PadRight(Viewport.Width)[..Viewport.Width];
            SetAttribute(attr);
            Move(0, row);
            AddStr(padded);
            foreach (var span in current?.Spans ?? [])
            {
                if (span.Start >= Viewport.Width)
                {
                    break;
                }

                SetAttribute(span.Attr);
                Move(span.Start, row);
                AddStr(padded[span.Start..Math.Min(span.Start + span.Length, Viewport.Width)]);
            }
            if (SelectionOn(i) is var (from, to) && from < Viewport.Width)
            {
                to = Math.Min(to, Math.Max(from, Math.Min(text.Length, Viewport.Width)));
                if (to > from)
                {
                    SetAttribute(SelectionAttr);
                    Move(from, row);
                    AddStr(padded[from..to]);
                }
            }
        }
        return true;
    }

    protected override bool OnKeyDown(Key key)
    {
        var collapsibles = Blocks.Where(b => b.Collapsible).ToList();
        if (key == Key.CursorUp)
        {
            _selected = Math.Max(0, _selected - 1);
            ScrollTo(collapsibles);
            return true;
        }
        if (key == Key.CursorDown)
        {
            _selected = Math.Min(collapsibles.Count - 1, _selected + 1);
            ScrollTo(collapsibles);
            return true;
        }
        if ((key == Key.Enter || key == Key.Space) && _selected >= 0 && _selected < collapsibles.Count)
        {
            Toggle(collapsibles[_selected]);
            return true;
        }
        if (key == Key.C.WithCtrl && HasSelection)
        {
            CopySelection();
            return true;
        }
        if (key == Key.PageUp)
        {
            Scroll(-Viewport.Height + 1);
            return true;
        }
        if (key == Key.PageDown)
        {
            Scroll(Viewport.Height - 1);
            return true;
        }
        if (key == Key.End)
        {
            _follow = true;
            Changed();
            return true;
        }
        return base.OnKeyDown(key);
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledUp))
        {
            Scroll(-3);
            return true;
        }
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown))
        {
            Scroll(3);
            return true;
        }
        if (mouse.Position is not { } p)
        {
            return base.OnMouseEvent(mouse);
        }

        if (p.Y < 0)
        {
            Scroll(-1);
        }
        else if (p.Y >= Viewport.Height)
        {
            Scroll(1);
        }

        int line = Math.Clamp(_scroll + Math.Clamp(p.Y, 0, Viewport.Height - 1), 0, Math.Max(0, _lines.Count - 1));
        var cell = (line, Math.Max(0, p.X));

        if (mouse.Flags.HasFlag(MouseFlags.LeftButtonPressed) && !_dragging)
        {
            _dragging = true;
            _anchor = _caret = cell;
            App?.Mouse.GrabMouse(this);
            SetNeedsDraw();
            return true;
        }
        if (_dragging && mouse.Flags.HasFlag(MouseFlags.LeftButtonReleased))
        {
            _dragging = false;
            App?.Mouse.UngrabMouse();
            _caret = cell;
            if (_anchor == _caret)
            {
                _anchor = _caret = null;
                if (line < _lines.Count && _lines[line].Header)
                {
                    var block = _lines[line].Block;
                    _selected = Blocks.Where(b => b.Collapsible).ToList().IndexOf(block);
                    Toggle(block);
                }
            }
            else
            {
                CopySelection();
            }
            SetNeedsDraw();
            return true;
        }
        if (_dragging)
        {
            _caret = cell;
            SetNeedsDraw();
        }
        return true;
    }

    private static (int Line, int Col) Order((int Line, int Col) a, (int Line, int Col) b, out (int Line, int Col) end)
    {
        bool aFirst = a.Line < b.Line || (a.Line == b.Line && a.Col <= b.Col);
        end = aFirst ? b : a;
        return aFirst ? a : b;
    }

    private void Rebuild()
    {
        int width = Math.Max(10, Viewport.Width - 1);
        _lines = [];
        foreach (var b in Blocks)
        {
            switch (b.Kind)
            {
                case BlockKind.User:
                    foreach (var l in Wrap("> " + b.Body + (b.Status.Length > 0 ? $"  [{b.Status}]" : string.Empty), width))
                    {
                        _lines.Add(new Line(b, l, false));
                    }

                    break;
                case BlockKind.Reasoning or BlockKind.Tool or BlockKind.Compaction:
                    string arrow = b.Expanded ? "▾" : "▸";
                    _lines.Add(new Line(b, $"{arrow} {b.Title}  {b.Status}", true));
                    if (b.Expanded)
                    {
                        foreach (var l in Wrap(b.Body.ToString(), width - 4))
                        {
                            _lines.Add(new Line(b, "    " + l, false));
                        }
                    }

                    break;
                case BlockKind.Answer:
                    foreach (var l in Markdown(b, width))
                    {
                        _lines.Add(new Line(b, l.Text, false, l.Spans, l.Fill));
                    }

                    break;
                default:
                    foreach (var l in Wrap(b.Body.ToString(), width))
                    {
                        _lines.Add(new Line(b, l, false));
                    }

                    break;
            }
            if (b.Kind is BlockKind.Answer or BlockKind.Notice or BlockKind.Error or BlockKind.User)
            {
                _lines.Add(new Line(b, string.Empty, false));
            }
        }
        var live = Blocks.ToHashSet();
        foreach (var gone in _rendered.Keys.Where(b => !live.Contains(b)).ToList())
        {
            _rendered.Remove(gone);
        }

        int max = Math.Max(0, _lines.Count - Viewport.Height);
        if (_follow)
        {
            _scroll = max;
        }

        _scroll = Math.Clamp(_scroll, 0, max);
    }

    private List<StyledLine> Markdown(Block block, int width)
    {
        if (_rendered.TryGetValue(block, out var cached) && cached.Length == block.Body.Length && cached.Width == width)
        {
            return cached.Lines;
        }

        var lines = MarkdownRenderer.Render(block.Body.ToString(), width);
        _rendered[block] = (block.Body.Length, width, lines);
        return lines;
    }

    private void ScrollTo(List<Block> collapsibles)
    {
        if (_selected < 0 || _selected >= collapsibles.Count)
        {
            return;
        }

        Rebuild();
        int line = _lines.FindIndex(l => l.Block == collapsibles[_selected] && l.Header);
        if (line < _scroll)
        {
            _scroll = line;
        }
        else if (line >= _scroll + Viewport.Height)
        {
            _scroll = line - Viewport.Height + 1;
        }

        _follow = false;
        SetNeedsDraw();
    }

    private (int From, int To)? SelectionOn(int line)
    {
        if (_anchor is not { } a || _caret is not { } c || a == c)
        {
            return null;
        }

        var start = Order(a, c, out var end);
        if (line < start.Line || line > end.Line)
        {
            return null;
        }

        return (line == start.Line ? start.Col : 0, line == end.Line ? end.Col : int.MaxValue);
    }

    private string SelectedText()
    {
        if (_anchor is not { } a || _caret is not { } c)
        {
            return string.Empty;
        }

        var start = Order(a, c, out var end);
        var text = new StringBuilder();
        for (int i = start.Line; i <= end.Line && i < _lines.Count; i++)
        {
            string line = _lines[i].Text;
            var (from, to) = SelectionOn(i)!.Value;
            text.Append(line[Math.Min(from, line.Length)..Math.Min(to, line.Length)].TrimEnd());
            if (i < end.Line)
            {
                text.Append('\n');
            }
        }
        return text.ToString();
    }
}
