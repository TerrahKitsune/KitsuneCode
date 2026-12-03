using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Core.Control;

/// <summary>
/// Stored messages as the events they were: what <c>kc read</c> prints and a client replays to rebuild a session. A message
/// gives the same events the live stream gave for it, except that its text and reasoning come as one event per part and
/// nothing has an <see cref="SessionEvent.EventId"/>.
/// </summary>
public static class SessionReplay
{
    /// <summary>The session's own line, then the events of <paramref name="messages"/> in order.</summary>
    public static IEnumerable<SessionEvent> Of(SessionInfo session, IEnumerable<Message> messages, IReadOnlyDictionary<string, string> agentNames)
    {
        yield return new SessionStarted(session.Id, session.LastAgent ?? string.Empty, session.LastModel ?? string.Empty, true) { Ts = session.CreatedAt };
        foreach (var message in messages)
        {
            foreach (var e in Of(message, agentNames))
            {
                yield return e;
            }
        }
    }

    /// <summary>
    /// What came after message <paramref name="from"/>, for a client that has everything up to it: the events of the session's own messages after it, never
    /// more than the last <paramref name="last"/> messages. A <see cref="SessionReset"/> comes first when <paramref name="from"/> is no longer in the session
    /// (an undo or a clear took it away) or when more than <paramref name="last"/> messages came after it: what follows does not join onto what the client has.
    /// </summary>
    public static IEnumerable<SessionEvent> Since(IEnumerable<Message> messages, string from, int? last, IReadOnlyDictionary<string, string> agentNames)
    {
        var own = messages.Where(m => m.SubagentId is null).ToList();
        int at = own.FindIndex(m => m.Id == from);
        bool reset = at < 0;
        var after = own.Skip(at + 1).ToList();
        if (last is { } n && after.Count > n)
        {
            after = after.Skip(after.Count - n).ToList();
            reset = true;
        }

        if (reset)
        {
            yield return new SessionReset();
        }

        foreach (var message in after)
        {
            foreach (var e in Of(message, agentNames))
            {
                yield return e;
            }
        }
    }

    /// <summary>
    /// The session's line, then the events of what the model sees (<see cref="AgentSession.ContextOf"/>): after a compaction its summary first, then the
    /// messages it kept and everything since.
    /// </summary>
    public static IEnumerable<SessionEvent> ContextOf(SessionInfo session, IReadOnlyList<Message> messages, IReadOnlyDictionary<string, string> agentNames)
    {
        yield return new SessionStarted(session.Id, session.LastAgent ?? string.Empty, session.LastModel ?? string.Empty, true) { Ts = session.CreatedAt };
        var context = AgentSession.ContextOf(messages);
        if (messages.LastOrDefault(AgentSession.IsCompaction) is { } marker)
        {
            foreach (var e in Of(marker, agentNames))
            {
                yield return e;
            }

            context = [.. context.Skip(1)];
        }

        foreach (var message in context)
        {
            foreach (var e in Of(message, agentNames))
            {
                yield return e;
            }
        }
    }

    public static IEnumerable<SessionEvent> Of(Message message, IReadOnlyDictionary<string, string> agentNames)
    {
        string agent = agentNames.TryGetValue(message.AgentHash, out string? name) ? name : message.AgentHash;
        var stored = StoredMessage.Of(message, agent);
        if (message.Role == Role.User)
        {
            yield return new UserMessage(message.Text, [.. message.Parts.OfType<ImagePart>().Select(p => p.Image)], message.Synthetic, message.Source)
            {
                Stored = stored, Ts = message.CreatedAt,
            };
            yield break;
        }

        if (message.Parts.OfType<CompactionPart>().FirstOrDefault() is { } compaction)
        {
            yield return new CompactionHappened(compaction.Trigger, compaction.Summary, compaction.KeepFromSeq, compaction.PromptSeq)
            {
                Stored = stored, Ts = message.CreatedAt,
            };
            yield break;
        }

        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case ReasoningPart { Text.Length: > 0 } reasoning:
                    yield return new ReasoningDelta(reasoning.Text) { Stored = stored, Ts = message.CreatedAt };
                    break;
                case TextPart { Text.Length: > 0 } text:
                    yield return new TextDelta(text.Text) { Stored = stored, Ts = message.CreatedAt };
                    break;
                case ToolCallPart { StartedAt: { } started } call:
                    yield return new ToolStarted(call.CallId, call.Tool, call.Input) { Stored = stored, Ts = started };
                    if (call.Status != ToolStatus.Running)
                    {
                        yield return new ToolFinished(call.CallId, call.Tool, call.Status.ToString().ToLowerInvariant(), call.Output, call.Truncated, call.Ms ?? 0)
                        {
                            Images = call.Images, Stored = stored, Ts = started + TimeSpan.FromMilliseconds(call.Ms ?? 0),
                        };
                    }

                    break;
            }
        }
    }
}
