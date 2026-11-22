using System.Text;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// Moves <c>&lt;think&gt;…&lt;/think&gt;</c> out of streamed answer text into reasoning, for models that emit their
/// reasoning that way (<c>thinkTags: true</c>). Tags may be split across chunks.
/// </summary>
public sealed class ThinkTagSplitter
{
    const string Open = "<think>";
    const string Close = "</think>";

    readonly StringBuilder _pending = new();
    bool _inside;

    /// <summary>Feeds a chunk of content; returns what is reasoning and what is text so far.</summary>
    public IEnumerable<ProviderEvent> Feed(string chunk)
    {
        _pending.Append(chunk);
        while (true)
        {
            string buffer = _pending.ToString();
            string tag = _inside ? Close : Open;
            int at = buffer.IndexOf(tag, StringComparison.Ordinal);
            if (at >= 0)
            {
                if (at > 0) yield return Emit(buffer[..at]);
                _pending.Remove(0, at + tag.Length);
                _inside = !_inside;
                continue;
            }
            // Hold back a tail that could be the start of a tag.
            int keep = PartialTagLength(buffer, tag);
            if (buffer.Length - keep > 0) yield return Emit(buffer[..^keep]);
            _pending.Remove(0, buffer.Length - keep);
            yield break;
        }
    }

    public IEnumerable<ProviderEvent> Flush()
    {
        if (_pending.Length == 0) yield break;
        yield return Emit(_pending.ToString());
        _pending.Clear();
    }

    ProviderEvent Emit(string text) => _inside ? new ReasoningChunk(text) : new TextChunk(text);

    static int PartialTagLength(string buffer, string tag)
    {
        for (int length = Math.Min(tag.Length - 1, buffer.Length); length > 0; length--)
            if (buffer.EndsWith(tag[..length], StringComparison.Ordinal)) return length;
        return 0;
    }
}
