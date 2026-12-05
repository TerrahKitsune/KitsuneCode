using System.Diagnostics;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The speed of a reply while it streams, from the pieces that have arrived: reasoning, tool calls and answer alike.
/// A local server sends about one token a piece; a hosted one sends several, so there the figure reads low.
/// </summary>
internal sealed class StreamSpeed
{
    /// <summary>The first second of a stream is too short to give a steady figure.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private long _firstAt;
    private long _pieces;

    /// <summary>A piece arrived at <paramref name="timestamp"/> (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void Count(long timestamp)
    {
        lock (_lock)
        {
            if (_pieces == 0)
            {
                _firstAt = timestamp;
            }

            _pieces++;
        }
    }

    /// <summary>The speed at <paramref name="timestamp"/>; null until the stream has run for <see cref="Settle"/>.</summary>
    public OutputSpeed? At(long timestamp)
    {
        lock (_lock)
        {
            if (_pieces < 2)
            {
                return null;
            }

            var streaming = Stopwatch.GetElapsedTime(_firstAt, timestamp);
            if (streaming < Settle)
            {
                return null;
            }

            // The first piece starts the clock, so the pieces after it are what the time was spent on.
            return new OutputSpeed((_pieces - 1) / streaming.TotalSeconds, Live: true);
        }
    }
}
