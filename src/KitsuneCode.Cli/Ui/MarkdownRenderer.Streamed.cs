using System.Text;
using Markdig.Syntax;

namespace KitsuneCode.Cli.Ui;

/// <content>An answer that is laid out again and again while it is being written.</content>
internal static partial class MarkdownRenderer
{
    /// <summary>
    /// The rows of one answer as it grows. A top-level block that has another one after it no longer changes, so its rows are kept and only the
    /// text from the last block on is parsed each time. The rows are the ones <see cref="Render"/> gives for the whole text.
    /// </summary>
    internal sealed class Streamed
    {
        private readonly List<StyledLine> _settled = [];
        private int _width;
        private int _settledChars;
        private bool _whole;

        public List<StyledLine> Render(StringBuilder body, int width)
        {
            width = Math.Max(8, width);
            if (width != _width || body.Length < _settledChars)
            {
                _width = width;
                _settledChars = 0;
                _settled.Clear();
                _whole = false;
            }

            if (!_whole)
            {
                try
                {
                    if (FromTheLastBlock(body, width) is { } lines)
                    {
                        return lines;
                    }
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
                {
                    // Markup the layout can't take: the whole text is shown plain, as for an answer that is not streamed.
                }

                _whole = true;
            }

            return MarkdownRenderer.Render(body.ToString(), width);
        }

        private static void Add(List<StyledLine> lines, List<Row> rows)
        {
            if (lines.Count > 0)
            {
                lines.Add(ToLine(new Row([])));
            }

            lines.AddRange(rows.Select(ToLine));
        }

        /// <summary>The kept rows and those of the text after them; null when the text has to be laid out as a whole.</summary>
        private List<StyledLine>? FromTheLastBlock(StringBuilder body, int width)
        {
            string text = body.ToString(_settledChars, body.Length - _settledChars);

            // Where a block starts is counted in the text as it was written, so text that has to be changed first settles nothing.
            bool canSettle = !text.Contains('\r');
            if (!canSettle)
            {
                text = text.Replace("\r", string.Empty);
            }

            var document = Markdig.Markdown.Parse(text, Pipeline);

            // A link's definition changes links anywhere in the answer, in blocks already kept too.
            if (document.Any(block => block is LinkReferenceDefinitionGroup))
            {
                return null;
            }

            var finished = canSettle ? _settled : [.. _settled];
            for (int i = 0; i < document.Count - 1; i++)
            {
                Add(finished, BlockRowsCached(document, i, text, width));
            }

            var lines = new List<StyledLine>(finished);
            if (document.Count > 0)
            {
                Add(lines, BlockRows(document[^1], text, width, Plain));
            }

            if (canSettle && document.Count > 1)
            {
                // From the start of its line: a block's own span begins after the indent that makes it what it is.
                int start = document[^1].Span.Start;
                _settledChars += start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
            }

            return lines;
        }
    }
}
