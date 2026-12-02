using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Passes a session's events on to its own sink and to whoever follows them over the control pipe. Subscribers must
/// not block; one that throws is dropped from that event only.
/// </summary>
public sealed class EventBroadcaster(IRunEventSink inner) : IRunEventSink
{
    private readonly List<Action<RunEvent>> _subscribers = [];

    public void Emit(RunEvent e)
    {
        inner.Emit(e);
        Action<RunEvent>[] subscribers;
        lock (_subscribers)
        {
            subscribers = [.. _subscribers];
        }

        foreach (var subscriber in subscribers)
        {
            try
            {
                subscriber(e);
            }
            catch (Exception) { }
        }
    }

    public IDisposable Subscribe(Action<RunEvent> subscriber)
    {
        lock (_subscribers)
        {
            _subscribers.Add(subscriber);
        }

        return new Subscription(this, subscriber);
    }

    private sealed class Subscription(EventBroadcaster owner, Action<RunEvent> subscriber) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._subscribers)
            {
                owner._subscribers.Remove(subscriber);
            }
        }
    }
}
