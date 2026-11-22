using System.Runtime.CompilerServices;

namespace KitsuneCode.Core.Providers;

/// <summary>A server-sent event's joined <c>data:</c> lines.</summary>
public sealed record SseEvent(string Data);

public static class Sse
{
    /// <summary>
    /// The events of a stream. An event is complete at its blank line; one cut off by the end of the stream is
    /// dropped, so a partial JSON line never reaches the caller.
    /// </summary>
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream);
        var data = new List<string>();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Count > 0) yield return new SseEvent(string.Join("\n", data));
                data.Clear();
                continue;
            }
            if (line.StartsWith(':')) continue;
            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            if (field == "data") data.Add(value);
        }
    }
}
