using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Passes a session's events on to its own sink and to whoever follows them over the control pipe. Subscribers must
/// not block; one that throws is dropped from that event only. Text and reasoning that arrive a little at a time are
/// joined into fewer events (see <see cref="DeltaWindow"/>).
/// </summary>
public sealed class EventBroadcaster(IRunEventSink inner, TimeSpan? deltaWindow = null) : IRunEventSink
{
    /// <summary>
    /// How long pieces of one text or reasoning are collected before they go out as one event. The first piece of a
    /// string is never held. Zero sends every piece on its own.
    /// </summary>
    public static readonly TimeSpan DeltaWindow = TimeSpan.FromMilliseconds(100);

    private readonly TimeSpan _window = deltaWindow ?? DeltaWindow;
    private readonly List<Action<SessionEvent>> _subscribers = [];
    private readonly Lock _emitting = new();
    private long _lastEventId;

    // The string the last delivered event belongs to, and when it went out: pieces of the same string wait until the window is up.
    private StoredEvent? _lastDelta;
    private DateTimeOffset _lastDeltaAt;
    private StoredEvent? _held;
    private long _heldVersion;

    public void Emit(SessionEvent e)
    {
        // Numbering and delivery are one step, so every follower hears the events in the order of their ids.
        lock (_emitting)
        {
            if (e is not (TextDelta or ReasoningDelta) || _window <= TimeSpan.Zero)
            {
                SendHeld();
                _lastDelta = null;
                Deliver(e);
                return;
            }

            var delta = (StoredEvent)e;
            if (_held is not null && SameString(_held, delta))
            {
                _held = Joined(_held, delta);
                return;
            }

            SendHeld();
            var sinceLast = DateTimeOffset.UtcNow - _lastDeltaAt;
            if (_lastDelta is null || !SameString(_lastDelta, delta) || sinceLast >= _window)
            {
                DeliverDelta(delta);
                return;
            }

            _held = delta;
            long version = ++_heldVersion;
            _ = SendHeldAfterAsync(_window - sinceLast, version);
        }
    }

    public IDisposable Subscribe(Action<SessionEvent> subscriber)
    {
        // Whoever joins has read the text so far from the session itself, held pieces included: they go to the others first.
        lock (_emitting)
        {
            SendHeld();
            lock (_subscribers)
            {
                _subscribers.Add(subscriber);
            }
        }

        return new Subscription(this, subscriber);
    }

    private static bool SameString(StoredEvent a, StoredEvent b) => a.Type == b.Type && Equals(a.Stored, b.Stored);

    private static StoredEvent Joined(StoredEvent held, StoredEvent next) => (held, next) switch
    {
        (TextDelta a, TextDelta b) => a with { Text = a.Text + b.Text },
        (ReasoningDelta a, ReasoningDelta b) => a with { Text = a.Text + b.Text },
        _ => throw new InvalidOperationException("Only pieces of the same kind are joined."),
    };

    private async Task SendHeldAfterAsync(TimeSpan delay, long version)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        lock (_emitting)
        {
            // Something else sent it already, and what is held now has its own timer.
            if (_held is null || _heldVersion != version)
            {
                return;
            }

            SendHeld();
        }
    }

    private void SendHeld()
    {
        if (_held is not { } held)
        {
            return;
        }

        _held = null;
        DeliverDelta(held);
    }

    private void DeliverDelta(StoredEvent delta)
    {
        _lastDelta = delta;
        _lastDeltaAt = DateTimeOffset.UtcNow;
        Deliver(delta);
    }

    private void Deliver(SessionEvent e)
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
