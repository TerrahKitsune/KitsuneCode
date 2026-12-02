using Attribute = Terminal.Gui.Drawing.Attribute;

namespace KitsuneCode.Cli.Ui;

/// <summary>One row of the transcript: its block, text and, for markdown, the styled runs and full-width fill.</summary>
internal sealed record Line(Block Block, string Text, bool Header, IReadOnlyList<Span>? Spans = null, Attribute? Fill = null);
