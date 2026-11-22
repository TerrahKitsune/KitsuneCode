using System.Runtime.CompilerServices;

namespace KitsuneCode.Core.Providers;

/// <summary>A server-sent event: its <c>event:</c> name (if any) and joined <c>data:</c> lines.</summary>
public sealed record SseEvent(string? Event, string Data);

public static class Sse
{
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream);
        string? name = null;
        var data = new List<string>();
        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (data.Count > 0) yield return new SseEvent(name, string.Join("\n", data));
                name = null;
                data.Clear();
                continue;
            }
            if (line.StartsWith(':')) continue;
            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            if (field == "data") data.Add(value);
            else if (field == "event") name = value;
        }
        if (data.Count > 0) yield return new SseEvent(name, string.Join("\n", data));
    }
}
