using System.Diagnostics;

namespace KitsuneCode.Core.Providers;

/// <summary>Measures a call: duration and time to the first streamed token.</summary>
public sealed class CallTimer
{
    readonly Stopwatch _watch = Stopwatch.StartNew();
    public long? FirstTokenMs { get; private set; }
    public void Token() => FirstTokenMs ??= _watch.ElapsedMilliseconds;
    public long ElapsedMs => _watch.ElapsedMilliseconds;
}
