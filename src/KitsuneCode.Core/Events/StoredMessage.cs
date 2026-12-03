using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Events;

/// <summary>The stored message an event belongs to, as <c>kc read</c> and the stream both name it.</summary>
public sealed record StoredMessage(string MessageId, int Seq, string Agent, string Model, string? SubagentId)
{
    public static StoredMessage Of(Message message, string agent) => new(message.Id, message.Seq, agent, message.Model.Name, message.SubagentId);
}
