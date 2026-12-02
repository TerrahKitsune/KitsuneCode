namespace KitsuneCode.Core.Events;

/// <summary>Receives a session's events. Implementations must not block.</summary>
public interface IRunEventSink
{
    void Emit(RunEvent e);
}

/// <summary>
/// What a session reports while it runs. The full-screen view draws these; headless mode writes each as one JSON line.
/// </summary>
public abstract record RunEvent
{
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
}
