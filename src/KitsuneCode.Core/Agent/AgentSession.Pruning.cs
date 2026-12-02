using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Agent;

/// <content>
/// Older versions pruned the output of old tool calls: what is sent for such a call is a stub that points at the full
/// output saved in the session's log folder. Nothing prunes any more (any change to the history makes the server
/// reprocess the whole prompt), but sessions stored before that still hold pruned calls, which go on being sent as
/// their stub.
/// </content>
public sealed partial class AgentSession
{
    private static string PrunedStub(string path) => $"[output cleared to save context; full text in {path}]";

    private static Message CopyWithParts(Message m, IEnumerable<Part> parts) => new()
    {
        Id = m.Id, SessionId = m.SessionId, Seq = m.Seq, Role = m.Role, AgentHash = m.AgentHash, Model = m.Model,
        CreatedAt = m.CreatedAt, CompletedAt = m.CompletedAt, State = m.State, Synthetic = m.Synthetic, Finish = m.Finish, Error = m.Error, Source = m.Source, SubagentId = m.SubagentId,
        Parts = [.. parts],
    };

    /// <summary>The message as it is sent: pruned tool calls show their stub instead of their output (and no images).</summary>
    private static Message WithPrunedOutputs(Message m)
    {
        if (!m.ToolCalls.Any(c => c.Pruned && c.FullOutputPath is not null))
        {
            return m;
        }

        return CopyWithParts(m, m.Parts.Select(p => p is ToolCallPart { Pruned: true, FullOutputPath: { } path } c
            ? new ToolCallPart
            {
                Id = c.Id, CallId = c.CallId, Tool = c.Tool, Input = c.Input, RawInput = c.RawInput, Output = PrunedStub(path),
                Status = c.Status, StartedAt = c.StartedAt, Ms = c.Ms, HookChanged = c.HookChanged, Truncated = c.Truncated,
                FullOutputPath = path, Pruned = true,
            }
            : p));
    }
}
