using Attribute = Terminal.Gui.Drawing.Attribute;

namespace KitsuneCode.Cli.Ui;

/// <summary>One transcript row: its text, the styled runs over it and an optional full-width fill (code, rule).</summary>
internal sealed record StyledLine(string Text, IReadOnlyList<Span> Spans, Attribute? Fill = null);
