using System.Text;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// Moves <c>&lt;think&gt;…&lt;/think&gt;</c> out of streamed answer text into reasoning, for models that emit their
/// reasoning that way (<c>thinkTags: true</c>). Tags may be split across chunks.
/// </summary>
public sealed class ThinkTagSplitter
{
    private const string Open = "<think>";
    private const string Close = "</think>";

    private readonly StringBuilder _pending = new();
    private bool _inside;

    // Reasoning comes first. A tag after the reasoning has closed or the answer has begun is part of the answer ("use the <think> tag").
    private bool _reasoningOver;

    /// <summary>Feeds a chunk of content; returns what is reasoning and what is text so far.</summary>
    public IEnumerable<ProviderEvent> Feed(string chunk)
    {
        _pending.Append(chunk);
        while (true)
        {
            string buffer = _pending.ToString();
            if (_reasoningOver)
            {
                _pending.Clear();
                if (buffer.Length > 0)
                {
                    yield return new TextChunk(buffer);
                }

                yield break;
            }
            string tag = _inside ? Close : Open;
            int at = buffer.IndexOf(tag, StringComparison.Ordinal);
            if (at >= 0)
            {
                if (at > 0)
                {
                    yield return Emit(buffer[..at]);
                }

                if (_reasoningOver)
                {
                    _pending.Remove(0, at);
                    continue;
                } // the text just emitted began the answer: the tag is part of it
                _pending.Remove(0, at + tag.Length);
                if (_inside)
                {
                    _reasoningOver = true;
                }

                _inside = !_inside;
                continue;
            }

            // Hold back a tail that could be the start of a tag.
            int keep = PartialTagLength(buffer, tag);
            if (buffer.Length - keep > 0)
            {
                yield return Emit(buffer[..^keep]);
            }

            _pending.Remove(0, buffer.Length - keep);
            yield break;
        }
    }

    public IEnumerable<ProviderEvent> Flush()
    {
        if (_pending.Length == 0)
        {
            yield break;
        }

        yield return Emit(_pending.ToString());
        _pending.Clear();
    }

    private static int PartialTagLength(string buffer, string tag)
    {
        for (int length = Math.Min(tag.Length - 1, buffer.Length); length > 0; length--)
        {
            if (buffer.EndsWith(tag[..length], StringComparison.Ordinal))
            {
                return length;
            }
        }

        return 0;
    }

    private ProviderEvent Emit(string text)
    {
        if (_inside)
        {
            return new ReasoningChunk(text);
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            _reasoningOver = true;
        }

        return new TextChunk(text);
    }
}
