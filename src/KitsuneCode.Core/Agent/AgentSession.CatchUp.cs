using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Agent;

public sealed partial class AgentSession
{
    /// <summary>
    /// Hands <paramref name="deliver"/> the events after message <paramref name="from"/> (see <see cref="SessionReplay.Since"/>) as the session
    /// holds them in memory, so a reply being written is in them as it stands, and calls <paramref name="subscribe"/> in the same step: the reply's
    /// text and reasoning are changed and announced under one lock, so what the catch-up holds and what the subscription hears do not overlap or leave a gap.
    /// </summary>
    public void CatchUp(string from, int? last, Action<IReadOnlyList<SessionEvent>> deliver, Action subscribe)
    {
        var agentNames = _services.Store.AgentSnapshots(Id).ToDictionary(s => s.Hash, s => s.Name);
        lock (_streamLock)
        {
            List<Message> own;
            lock (_messagesLock)
            {
                own = [.. _messages];
            }

            deliver([.. SessionReplay.Since(own, from, last, agentNames)]);
            subscribe();
        }
    }
}
