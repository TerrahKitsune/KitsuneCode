namespace KitsuneCode.Core.Events;

/// <summary>Receives a session's events. Implementations must not block.</summary>
public interface IRunEventSink
{
    void Emit(SessionEvent e);
}

/// <summary>
/// One thing that happened in a session, in order. The full-screen view draws these; headless mode, the control pipe
/// and <c>kc read</c> write each as one JSON line (<see cref="Control.RunEventJson"/>).
/// </summary>
public abstract record SessionEvent
{
    public abstract EventType Type { get; }

    /// <summary>Position in the live stream of this session's process, counting up by one; null in a replay of stored history.</summary>
    public long? EventId { get; init; }

    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
}
