using KitsuneCode.Core.Tools;
using QueuedMessage = KitsuneCode.Core.Agent.AgentSession.QueuedMessage;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The messages sent to a session while a run is going. They wait here until the run takes them into the conversation at a step
/// boundary, or until whoever sent them takes them back. A run closes the queue when it is past its last step, so a late message
/// can be refused instead of waiting for a turn that never comes.
/// </summary>
/// <param name="changed">Called when the number of waiting messages changed.</param>
/// <param name="givenBack">Called when a message left the queue without going into a turn.</param>
internal sealed class MessageQueue(Action changed, Action givenBack)
{
    private readonly List<QueuedMessage> _waiting = [];
    private bool _closed;

    public int Count
    {
        get
        {
            lock (_waiting)
            {
                return _waiting.Count;
            }
        }
    }

    public void Add(string text, IReadOnlyList<ToolImage>? images)
    {
        lock (_waiting)
        {
            _waiting.Add(new QueuedMessage(text, images));
        }

        changed();
    }

    /// <summary>Adds a message only while the run can still take it: false once the queue is closed.</summary>
    public bool TryAdd(string text, IReadOnlyList<ToolImage>? images)
    {
        lock (_waiting)
        {
            if (_closed)
            {
                return false;
            }

            _waiting.Add(new QueuedMessage(text, images));
        }

        changed();
        return true;
    }

    /// <summary>The waiting messages, oldest first.</summary>
    public IReadOnlyList<QueuedMessage> Waiting()
    {
        lock (_waiting)
        {
            return [.. _waiting];
        }
    }

    /// <summary>Removes and returns the oldest message, for a turn; null when none is waiting.</summary>
    public QueuedMessage? TakeOldest()
    {
        QueuedMessage oldest;
        lock (_waiting)
        {
            if (_waiting.Count == 0)
            {
                return null;
            }

            oldest = _waiting[0];
            _waiting.RemoveAt(0);
        }

        changed();
        return oldest;
    }

    /// <summary>Removes and returns every message, oldest first, for a turn.</summary>
    public IReadOnlyList<QueuedMessage> TakeAll()
    {
        List<QueuedMessage> all;
        lock (_waiting)
        {
            all = [.. _waiting];
            _waiting.Clear();
        }

        if (all.Count > 0)
        {
            changed();
        }

        return all;
    }

    /// <summary>Gives the newest message back to whoever sent it; null when none is waiting.</summary>
    public QueuedMessage? GiveBackNewest()
    {
        QueuedMessage newest;
        lock (_waiting)
        {
            if (_waiting.Count == 0)
            {
                return null;
            }

            newest = _waiting[^1];
            _waiting.RemoveAt(_waiting.Count - 1);
        }

        changed();
        givenBack();
        return newest;
    }

    /// <summary>Gives the message <paramref name="id"/> back; null when it is not waiting (it may have been taken into the turn).</summary>
    public QueuedMessage? GiveBack(string id)
    {
        QueuedMessage? found;
        lock (_waiting)
        {
            found = _waiting.FirstOrDefault(q => q.Id == id);
            if (found is null)
            {
                return null;
            }

            _waiting.Remove(found);
        }

        changed();
        givenBack();
        return found;
    }

    /// <summary>Gives every message back, oldest first.</summary>
    public IReadOnlyList<QueuedMessage> GiveBackAll()
    {
        var all = TakeAll();
        if (all.Count > 0)
        {
            givenBack();
        }

        return all;
    }

    public void Open()
    {
        lock (_waiting)
        {
            _closed = false;
        }
    }

    public void Close()
    {
        lock (_waiting)
        {
            _closed = true;
        }
    }

    /// <summary>Closes the queue when nothing is waiting, in one step, so no message can arrive between the check and the run ending.</summary>
    public bool CloseIfEmpty()
    {
        lock (_waiting)
        {
            if (_waiting.Count > 0)
            {
                return false;
            }

            _closed = true;
            return true;
        }
    }
}
