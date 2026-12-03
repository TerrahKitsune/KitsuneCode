using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Passes a session's events on to its own sink and to whoever follows them over the control pipe. Subscribers must
/// not block; one that throws is dropped from that event only.
/// </summary>
public sealed class EventBroadcaster(IRunEventSink inner) : IRunEventSink
{
    private readonly List<Action<SessionEvent>> _subscribers = [];
    private readonly Lock _emitting = new();
    private long _lastEventId;

    public void Emit(SessionEvent e)
    {
        // Numbering and delivery are one step, so every follower hears the events in the order of their ids.
        lock (_emitting)
        {
            e = e with { EventId = ++_lastEventId };
            inner.Emit(e);
            Action<SessionEvent>[] subscribers;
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
    }

    public IDisposable Subscribe(Action<SessionEvent> subscriber)
    {
        lock (_subscribers)
        {
            _subscribers.Add(subscriber);
        }

        return new Subscription(this, subscriber);
    }

    private sealed class Subscription(EventBroadcaster owner, Action<SessionEvent> subscriber) : IDisposable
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
