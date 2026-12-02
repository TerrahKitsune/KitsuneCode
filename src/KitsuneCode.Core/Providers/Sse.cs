using System.Runtime.CompilerServices;

namespace KitsuneCode.Core.Providers;

public static class Sse
{
    /// <summary>How long a stream may say nothing before it counts as dropped. Generous: a long prompt can take minutes to process before the first token.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The events of a stream. An event is complete at its blank line; one cut off by the end of the stream is
    /// dropped, so a partial JSON line never reaches the caller. A stream that sends nothing for <paramref name="idleTimeout"/>
    /// (<see cref="IdleTimeout"/> when null) ends with an <see cref="IOException"/>.
    /// </summary>
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken, TimeSpan? idleTimeout = null)
    {
        var idle = idleTimeout ?? IdleTimeout;
        using var reader = new StreamReader(stream);
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var data = new List<string>();
        while (true)
        {
            silence.CancelAfter(idle);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(silence.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"The server sent nothing for {idle.TotalSeconds:0.##} seconds.");
            }
            if (line is null)
            {
                yield break;
            }

            if (line.Length == 0)
            {
                if (data.Count > 0)
                {
                    yield return new SseEvent(string.Join("\n", data));
                }

                data.Clear();
                continue;
            }
            if (line.StartsWith(':'))
            {
                continue;
            }

            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            if (field == "data")
            {
                data.Add(value);
            }
        }
    }
}
