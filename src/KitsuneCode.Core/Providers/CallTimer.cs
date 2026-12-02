using System.Diagnostics;

namespace KitsuneCode.Core.Providers;

/// <summary>Measures a call: duration and time to the first streamed token.</summary>
public sealed class CallTimer
{
    private readonly Stopwatch _watch = Stopwatch.StartNew();

    public long? FirstTokenMs { get; private set; }
    public long ElapsedMs => _watch.ElapsedMilliseconds;

    public void Token() => FirstTokenMs ??= _watch.ElapsedMilliseconds;
}
