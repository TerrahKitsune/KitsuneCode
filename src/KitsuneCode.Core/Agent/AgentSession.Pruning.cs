using System.Text;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// Pruning, the first step of compaction: results of tool calls older than the last <c>keepSteps</c> steps are replaced,
/// in what is sent, by a stub that points at the full output saved in the session's log folder. The call itself (name and
/// input) stays, and the store keeps the whole output.
/// </summary>
public sealed partial class AgentSession
{
    /// <summary>A result shorter than this isn't worth a stub.</summary>
    const int MinPrunableChars = 300;

    static string PrunedStub(string path) => $"[output cleared to save context; full text in {path}]";

    static Message CopyWithParts(Message m, IEnumerable<Part> parts) => new()
    {
        Id = m.Id, SessionId = m.SessionId, Seq = m.Seq, Role = m.Role, AgentHash = m.AgentHash, Model = m.Model,
        CreatedAt = m.CreatedAt, CompletedAt = m.CompletedAt, State = m.State, Synthetic = m.Synthetic, Finish = m.Finish, Error = m.Error,
        Parts = [.. parts],
    };

    /// <summary>The message as it is sent: pruned tool calls show their stub instead of their output (and no images).</summary>
    static Message WithPrunedOutputs(Message m)
    {
        if (!m.ToolCalls.Any(c => c.Pruned && c.FullOutputPath is not null)) return m;
        return CopyWithParts(m, m.Parts.Select(p => p is ToolCallPart { Pruned: true, FullOutputPath: { } path } c
            ? new ToolCallPart
            {
                Id = c.Id, CallId = c.CallId, Tool = c.Tool, Input = c.Input, RawInput = c.RawInput, Output = PrunedStub(path),
                Status = c.Status, StartedAt = c.StartedAt, Ms = c.Ms, HookChanged = c.HookChanged, Truncated = c.Truncated,
                FullOutputPath = path, Pruned = true,
            }
            : p));
    }

    /// <summary>
    /// Prunes the tool output of every step older than the last <c>keepSteps</c> steps of the context. Returns how many
    /// results were pruned (0 when there was nothing worth pruning).
    /// </summary>
    int PruneOldToolOutputs()
    {
        var window = Context();
        var steps = window.Where(m => m.Role == Role.Assistant).ToList();
        int keep = Math.Max(1, Agent.Config.Compaction.KeepSteps);
        if (steps.Count <= keep) return 0;

        var byId = _messages.ToDictionary(m => m.Id);
        int pruned = 0;
        foreach (var step in steps.Take(steps.Count - keep))
        {
            var message = byId[step.Id];
            bool changed = false;
            foreach (var call in message.ToolCalls.Where(c => !c.Pruned && c.Status != ToolStatus.Running && c.Output.Length >= MinPrunableChars))
            {
                call.FullOutputPath ??= SaveFullOutput(call);
                call.Pruned = true;
                changed = true;
                pruned++;
            }
            if (changed) _services.Store.UpdateMessage(message);
        }
        if (pruned > 0) Log.Write($"pruned {pruned} old tool outputs");
        return pruned;
    }

    /// <summary>Saves a tool output that wasn't truncated, where the truncator would have put it.</summary>
    string SaveFullOutput(ToolCallPart call)
    {
        string path = Path.Combine(LogDir, "tool-output", $"{ToolPaths.SafeFileName(call.CallId)}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllText(path, call.Output, new UTF8Encoding(false));
        return path;
    }

    /// <summary>The context size estimate from the text alone, for after the context changed without a model call.</summary>
    void ResetContextEstimateFromText()
    {
        _contextTokens = 0;
        _pendingChars = SystemPrompt.Length + Context().Sum(MessageChars);
    }
}
