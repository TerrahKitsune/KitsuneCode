using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Agent;

internal sealed class RecordingSink : IRunEventSink
{
    public List<SessionEvent> Events { get; } = [];

    public void Emit(SessionEvent e)
    {
        lock (Events)
        {
            Events.Add(e);
        }
    }

    public IEnumerable<T> Of<T>()
    {
        lock (Events)
        {
            return [.. Events.OfType<T>()];
        }
    }
}
